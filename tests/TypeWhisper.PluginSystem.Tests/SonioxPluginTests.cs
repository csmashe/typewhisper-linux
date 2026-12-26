using System.Net;
using System.Text;
using System.Text.Json;
using TypeWhisper.Plugin.Soniox;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using SonioxSession = TypeWhisper.Plugin.Soniox.SonioxStreamingSession;

// The CapturingHandler lambdas assert on the outgoing 'request' (method, URI,
// headers) and return a canned response. ReSharper reads xUnit asserts as
// precondition checks and concludes 'request' is only validated, never used —
// but asserting on the request is exactly what these tests verify, so the
// inspection is a false positive here.
// ReSharper disable ParameterOnlyUsedForPreconditionCheck.Local

namespace TypeWhisper.PluginSystem.Tests;

public class SonioxPluginTests
{
    [Fact]
    public Task RequestFailures_AreClassified() =>
        ProviderFailureAssertions.VerifyAsync<SonioxPlugin>();


    [Fact]
    public void SupportsLanguageHints_IsTrue()
    {
        Assert.True(new SonioxPlugin().SupportsLanguageHints);
    }

    [Fact]
    public void BuildConfigMessage_PreservesHintOrder()
    {
        using var doc = JsonDocument.Parse(SonioxSession.BuildConfigMessage(SonioxModels.FallbackRealtimeModelId, ["de-DE", "en"]));
        Assert.Equal(["de-DE", "en"], doc.RootElement.GetProperty("language_hints").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public void PluginVersion_MatchesManifestVersion()
    {
        var manifest = LoadManifest();
        var sut = new SonioxPlugin();

        Assert.Equal(manifest.GetProperty("version").GetString(), sut.PluginVersion);
    }

    [Fact]
    public void Manifest_AdvertisesTranscriptionCapabilitiesAndApiKeyRequirement()
    {
        var manifest = LoadManifest();

        Assert.Equal("com.typewhisper.soniox", manifest.GetProperty("id").GetString());
        Assert.Equal("Soniox", manifest.GetProperty("name").GetString());
        Assert.Equal(["transcription"], manifest.GetProperty("categories").EnumerateArray().Select(e => e.GetString()!).ToArray());
        Assert.Equal("network", manifest.GetProperty("networkAccess").GetString());
        Assert.True(manifest.GetProperty("requiresApiKey").GetBoolean());
    }

    [Fact]
    public async Task ActivateAsync_RestoresApiKeyAndExposesAsyncModel()
    {
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };

        var sut = new SonioxPlugin();
        await sut.ActivateAsync(host);

        Assert.Equal("com.typewhisper.soniox", sut.PluginId);
        Assert.Equal("Soniox", sut.PluginName);
        Assert.Equal("soniox", sut.ProviderId);
        Assert.Equal("Soniox", sut.ProviderDisplayName);
        Assert.True(sut.IsConfigured);
        Assert.False(sut.SupportsTranslation);
        Assert.Equal("default", sut.SelectedModelId);
        Assert.Equal(["default"], sut.TranscriptionModels.Select(m => m.Id).ToArray());
    }

    [Fact]
    public async Task ActivateAsync_SetsIdentityAndSupportsStreaming()
    {
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };

        var sut = new SonioxPlugin();
        await sut.ActivateAsync(host);

        Assert.Equal("com.typewhisper.soniox", sut.PluginId);
        Assert.Equal("soniox", sut.ProviderId);
        Assert.True(sut.IsConfigured);
        Assert.True(sut.SupportsStreaming);
        Assert.False(sut.SupportsTranslation);
    }

    [Fact]
    public async Task StartStreamingAsync_Throws_WhenNotConfigured()
    {
        var sut = new SonioxPlugin();
        await sut.ActivateAsync(new TestPluginHostServices());

        await Assert.ThrowsAsync<PluginRequestException>(
            () => sut.StartStreamingAsync(null, CancellationToken.None)
        );
    }

    [Fact]
    public void ParseTranscript_GroupsTokensIntoSubtitleSegments()
    {
        const string transcript = """
                                  {
                                    "text": "The quick brown fox jumps. Over the lazy dog.",
                                    "tokens": [
                                      { "text": "The",    "start_ms": 0,    "end_ms": 400 },
                                      { "text": "quick",  "start_ms": 400,  "end_ms": 800 },
                                      { "text": "brown",  "start_ms": 800,  "end_ms": 1200 },
                                      { "text": "fox",    "start_ms": 1200, "end_ms": 1600 },
                                      { "text": "jumps.", "start_ms": 1600, "end_ms": 2000 },
                                      { "text": "Over",   "start_ms": 3000, "end_ms": 3400 },
                                      { "text": "the",    "start_ms": 3400, "end_ms": 3800 },
                                      { "text": "lazy",   "start_ms": 3800, "end_ms": 4200 },
                                      { "text": "dog.",   "start_ms": 4200, "end_ms": 4600 }
                                    ]
                                  }
                                  """;
        using var details = JsonDocument.Parse("{}");

        var result = SonioxPlugin.ParseTranscript(transcript, details.RootElement, null);

        // A sentence terminator ends the first segment; the >0.75s pause forces the
        // second — so nine word tokens collapse into two subtitle cues, not nine.
        Assert.Equal(2, result.Segments.Count);
        Assert.Equal("The quick brown fox jumps.", result.Segments[0].Text);
        Assert.Equal("Over the lazy dog.", result.Segments[1].Text);
    }

    [Fact]
    public void ParseTranscript_DropsTokensWithNonPositiveDuration()
    {
        const string transcript = """
                                  {
                                    "text": "Hello there",
                                    "tokens": [
                                      { "text": "Hello", "start_ms": 0,    "end_ms": 500 },
                                      { "text": "bad",   "start_ms": 1000, "end_ms": 1000 },
                                      { "text": "there", "start_ms": 1100, "end_ms": 1600 }
                                    ]
                                  }
                                  """;
        using var details = JsonDocument.Parse("{}");

        var result = SonioxPlugin.ParseTranscript(transcript, details.RootElement, null);

        var segment = Assert.Single(result.Segments);
        Assert.DoesNotContain("bad", segment.Text);
        Assert.Equal("Hello there", segment.Text);
    }

    [Fact]
    public void BuildConfigMessage_IncludesRawPcmFormatAndModel()
    {
        var json = SonioxSession.BuildConfigMessage(SonioxModels.FallbackRealtimeModelId, []);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.False(root.TryGetProperty("api_key", out _));
        Assert.Equal("stt-rt-v6", root.GetProperty("model").GetString());
        Assert.Equal("pcm_s16le", root.GetProperty("audio_format").GetString());
        Assert.Equal(16000, root.GetProperty("sample_rate").GetInt32());
        Assert.Equal(1, root.GetProperty("num_channels").GetInt32());
        Assert.True(root.GetProperty("enable_endpoint_detection").GetBoolean());
        Assert.True(root.GetProperty("enable_language_identification").GetBoolean());
        // No language → no hints.
        Assert.False(root.TryGetProperty("language_hints", out _));
    }

    [Fact]
    public void BuildConfigMessage_OmitsLanguageHints_WhenEmpty()
    {
        var json = SonioxSession.BuildConfigMessage(SonioxModels.FallbackRealtimeModelId, []);

        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.TryGetProperty("language_hints", out _));
    }

    [Fact]
    public void BuildConfigMessage_AddsLanguageHints_WhenLanguageGiven()
    {
        var json = SonioxSession.BuildConfigMessage(SonioxModels.FallbackRealtimeModelId, ["de"]);

        using var doc = JsonDocument.Parse(json);
        var hints = doc.RootElement.GetProperty("language_hints");
        Assert.Equal(JsonValueKind.Array, hints.ValueKind);
        Assert.Equal("de", hints[0].GetString());
    }

    [Fact]
    public void BuildConfigMessage_AddsContext_WhenGiven()
    {
        var context = SonioxPlugin.CreateRequestContext(
            PluginTranscriptionPrompt.Encode(null, ["Washington, D.C.", "Kubernetes"]), "Weekly ops sync");

        using var doc = JsonDocument.Parse(SonioxSession.BuildConfigMessage(SonioxModels.FallbackRealtimeModelId, [], context));

        var sent = doc.RootElement.GetProperty("context");
        Assert.Equal(["Washington, D.C.", "Kubernetes"], sent.GetProperty("terms").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal("Weekly ops sync", sent.GetProperty("text").GetString());
    }

    [Fact]
    public void BuildConfigMessage_OmitsContext_WhenNone()
    {
        using var doc = JsonDocument.Parse(SonioxSession.BuildConfigMessage(SonioxModels.FallbackRealtimeModelId, []));

        Assert.False(doc.RootElement.TryGetProperty("context", out _));
    }

    [Fact]
    public void CreateRequestContext_IsNullWithoutTermsOrText()
    {
        Assert.Null(SonioxPlugin.CreateRequestContext(null, null));
        Assert.Null(SonioxPlugin.CreateRequestContext(PluginTranscriptionPrompt.Encode(null, []), "   "));
    }

    // API prompt text can be the host's language-hint sentence, which language_hints already carries.
    [Fact]
    public void CreateRequestContext_DoesNotSendPromptText()
    {
        Assert.Null(SonioxPlugin.CreateRequestContext("The audio may be German or English.", null));

        var context = SonioxPlugin.CreateRequestContext(
            PluginTranscriptionPrompt.Encode("The audio may be German or English.", ["Jörg"]), null);

        Assert.NotNull(context);
        Assert.Equal(["terms"], context.Keys);
    }

    [Fact]
    public void CreateRequestContext_ClipsTermsToWhatTheContextTextLeaves()
    {
        var text = new string('x', SonioxPlugin.MaximumContextTextCharacters);
        var terms = Enumerable.Range(0, 1_000).Select(i => $"term{i:D4}").ToList();

        var context = SonioxPlugin.CreateRequestContext(PluginTranscriptionPrompt.Encode(null, terms), text)!;

        var sentTerms = (string[])context["terms"];
        var termChars = sentTerms.Sum(t => t.Length) + (sentTerms.Length - 1) * 2;
        Assert.True(termChars + text.Length <= SonioxPlugin.MaximumContextCharacters);
        Assert.Equal(terms.Take(sentTerms.Length), sentTerms);
        Assert.Equal(text, context["text"]);
    }

    [Fact]
    public async Task DictionaryTerms_AreStructuredAndShareTheContextAllowance()
    {
        var host = new TestPluginHostServices();
        var sut = new SonioxPlugin();
        await sut.ActivateAsync(host);

        Assert.True(sut.SupportsStructuredDictionaryTerms);
        Assert.Equal(SonioxPlugin.MaximumContextCharacters, sut.DictionaryTermsBudget.MaxTotalChars);

        await sut.SetSettingValueAsync(SonioxPlugin.ContextSettingKey, "  Weekly ops sync  ");

        Assert.Equal(SonioxPlugin.MaximumContextCharacters - "Weekly ops sync".Length, sut.DictionaryTermsBudget.MaxTotalChars);
    }

    [Fact]
    public async Task TranscriptionContext_IsTrimmedCappedPersistedAndReloaded()
    {
        var host = new TestPluginHostServices();
        var sut = new SonioxPlugin();
        await sut.ActivateAsync(host);

        await sut.SetSettingValueAsync(SonioxPlugin.ContextSettingKey, "  " + new string('a', SonioxPlugin.MaximumContextTextCharacters + 50));

        var saved = host.GetSetting<string>(SonioxPlugin.ContextSettingKey);
        Assert.Equal(new string('a', SonioxPlugin.MaximumContextTextCharacters), saved);
        Assert.Equal(saved, await sut.GetSettingValueAsync(SonioxPlugin.ContextSettingKey));

        var restarted = new SonioxPlugin();
        await restarted.ActivateAsync(host);
        Assert.Equal(saved, await restarted.GetSettingValueAsync(SonioxPlugin.ContextSettingKey));

        await restarted.SetSettingValueAsync(SonioxPlugin.ContextSettingKey, null);
        Assert.Equal("", host.GetSetting<string>(SonioxPlugin.ContextSettingKey));
    }

    [Fact]
    public void GetSettingDefinitions_OffersMultilineTranscriptionContext()
    {
        var definition = Assert.Single(
            new SonioxPlugin().GetSettingDefinitions(), d => d.Key == SonioxPlugin.ContextSettingKey);

        Assert.Equal(PluginSettingKind.Multiline, definition.Kind);
    }

    [Fact]
    public async Task TranscribeAsync_SendsDictionaryTermsAndContextTextAsSonioxContext()
    {
        string? createBody = null;
        var handler = new SonioxFlowHandler(body => createBody = body);
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        host.SetSetting(SonioxPlugin.ContextSettingKey, "Weekly ops sync");
        using var httpClient = new HttpClient(handler);
        var sut = new SonioxPlugin(httpClient, pollDelay: TimeSpan.Zero, maxPollAttempts: 2);
        await sut.ActivateAsync(host);

        await sut.TranscribeAsync(
            [1, 2, 3], null, translate: false,
            PluginTranscriptionPrompt.Encode(null, ["Washington, D.C.", "Kubernetes"]), CancellationToken.None);
        await sut.LastCleanupTask;

        using var doc = JsonDocument.Parse(createBody!);
        var context = doc.RootElement.GetProperty("context");
        Assert.Equal(["Washington, D.C.", "Kubernetes"], context.GetProperty("terms").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal("Weekly ops sync", context.GetProperty("text").GetString());
    }

    [Fact]
    public async Task TranscribeWithLanguageHintsAsync_SendsDictionaryTermsAsSonioxContext()
    {
        string? createBody = null;
        var handler = new SonioxFlowHandler(body => createBody = body);
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        using var httpClient = new HttpClient(handler);
        var sut = new SonioxPlugin(httpClient, pollDelay: TimeSpan.Zero, maxPollAttempts: 2);
        await sut.ActivateAsync(host);

        await sut.TranscribeWithLanguageHintsAsync(
            [1, 2, 3], ["de", "en"], translate: false,
            PluginTranscriptionPrompt.Encode(null, ["Jörg"]), CancellationToken.None);
        await sut.LastCleanupTask;

        using var doc = JsonDocument.Parse(createBody!);
        var context = doc.RootElement.GetProperty("context");
        Assert.Equal(["Jörg"], context.GetProperty("terms").EnumerateArray().Select(t => t.GetString()));
        Assert.False(context.TryGetProperty("text", out _));
    }

    [Fact]
    public async Task TranscribeAsync_OmitsContextWithoutTermsOrText()
    {
        string? createBody = null;
        var handler = new SonioxFlowHandler(body => createBody = body);
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        using var httpClient = new HttpClient(handler);
        var sut = new SonioxPlugin(httpClient, pollDelay: TimeSpan.Zero, maxPollAttempts: 2);
        await sut.ActivateAsync(host);

        await sut.TranscribeAsync([1, 2, 3], null, translate: false, prompt: null, CancellationToken.None);
        await sut.LastCleanupTask;

        using var doc = JsonDocument.Parse(createBody!);
        Assert.False(doc.RootElement.TryGetProperty("context", out _));
    }

    [Fact]
    public async Task StartStreamingWithPrompt_SendsDictionaryTermsAndContextText()
    {
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        host.SetSetting(SonioxPlugin.ContextSettingKey, "Weekly ops sync");
        using var httpClient = new HttpClient(new CapturingHandler((request, _) =>
            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}")));
        var sut = new SonioxPlugin(httpClient);
        await sut.ActivateAsync(host);
        IReadOnlyDictionary<string, object>? connectedContext = null;
        IReadOnlyList<string>? connectedHints = null;
        sut.ConnectStreaming = (_, _, _, hints, context, _) =>
        {
            connectedHints = hints;
            connectedContext = context;
            throw new InvalidOperationException("connection captured");
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.StartStreamingWithLanguageHintsAndPromptAsync(
            ["de"], PluginTranscriptionPrompt.Encode(null, ["Kubernetes"]), CancellationToken.None));

        Assert.Equal(["de"], connectedHints);
        Assert.NotNull(connectedContext);
        Assert.Equal(["Kubernetes"], (string[])connectedContext["terms"]);
        Assert.Equal("Weekly ops sync", connectedContext["text"]);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.StartStreamingWithLanguageHintsAsync(["de"], CancellationToken.None));
        Assert.Equal(["text"], connectedContext!.Keys);
    }

    [Fact]
    public void ParseMessage_DiscriminatesFinalAndNonFinalTokens()
    {
        var message = SonioxSession.ParseMessage(
            """
            { "tokens": [
                { "text": "Hello", "is_final": true },
                { "text": " world", "is_final": false }
            ] }
            """
        );

        Assert.Null(message.Error);
        Assert.False(message.Finished);
        Assert.Equal(2, message.Tokens.Count);
        Assert.Equal(new SonioxSession.SonioxToken("Hello", true), message.Tokens[0]);
        Assert.Equal(new SonioxSession.SonioxToken(" world", false), message.Tokens[1]);
    }

    [Fact]
    public void ParseMessage_DetectsFinished()
    {
        var message = SonioxSession.ParseMessage("""{ "tokens": [], "finished": true }""");

        Assert.True(message.Finished);
        Assert.Empty(message.Tokens);
        Assert.Null(message.Error);
    }

    [Fact]
    public void ParseMessage_SurfacesErrorMessage()
    {
        var message = SonioxSession.ParseMessage(
            """{ "tokens": [], "error_code": 503, "error_message": "service unavailable" }"""
        );

        Assert.Equal(503, message.Error?.Code);
        Assert.Equal("service unavailable", message.Error?.Message);
    }

    [Fact]
    public void ParseMessage_SurfacesError_WhenOnlyCodePresent()
    {
        var message = SonioxSession.ParseMessage("""{ "error_code": 401 }""");

        Assert.Equal(401, message.Error?.Code);
    }

    [Fact]
    public void ParseMessage_Throws_OnMalformedJson()
    {
        Assert.ThrowsAny<JsonException>(() => SonioxSession.ParseMessage("not json {"));
    }

    [Fact]
    public void Aggregator_AccumulatesFinals_AndReplacesProvisionalTail()
    {
        var aggregator = new SonioxTranscriptAggregator();

        var first = aggregator.Apply(
            new SonioxSession.SonioxMessage(
                [new SonioxSession.SonioxToken("Hello", true),
                 new SonioxSession.SonioxToken(" wor", false)],
                Finished: false
            ),
            endOfAudioSent: false
        );
        Assert.Equal("Hello wor", first.PreviewText);
        Assert.False(first.Finished);

        // Next message: the provisional tail is replaced (not appended), and a new
        // final token is committed.
        var second = aggregator.Apply(
            new SonioxSession.SonioxMessage(
                [new SonioxSession.SonioxToken(" world", true),
                 new SonioxSession.SonioxToken(" how", false)],
                Finished: false
            ),
            endOfAudioSent: false
        );
        Assert.Equal("Hello world how", second.PreviewText);
        Assert.Equal("Hello world", second.FinalText);
    }

    [Fact]
    public void Aggregator_ProducesFullTranscript_OnFinished()
    {
        var aggregator = new SonioxTranscriptAggregator();
        aggregator.Apply(Final("Hello"), endOfAudioSent: false);
        aggregator.Apply(Final(" there"), endOfAudioSent: false);
        var finished = aggregator.Apply(
            new SonioxSession.SonioxMessage([], Finished: true),
            endOfAudioSent: true
        );

        Assert.True(finished.Finished);
        Assert.Equal("Hello there", finished.FinalText);
        Assert.Equal("Hello there", aggregator.FinalText);
    }

    [Fact]
    public void Aggregator_SkipsControlTokens()
    {
        var aggregator = new SonioxTranscriptAggregator();
        var update = aggregator.Apply(
            new SonioxSession.SonioxMessage(
                [new SonioxSession.SonioxToken("Hi", true),
                 new SonioxSession.SonioxToken("<end>", true)],
                Finished: false
            ),
            endOfAudioSent: false
        );

        Assert.Equal("Hi", update.FinalText);
        Assert.DoesNotContain("<end>", update.PreviewText);
    }

    [Fact]
    public async Task SetApiKeyAsync_NotifiesOnlyWhenConfigurationStateChanges()
    {
        var host = new TestPluginHostServices();
        var sut = new SonioxPlugin();
        await sut.ActivateAsync(host);

        await sut.SetApiKeyAsync(" soniox-key ");
        await sut.SetApiKeyAsync("soniox-key");
        await sut.SetApiKeyAsync("");

        Assert.Equal(2, host.NotifyCapabilitiesChangedCount);
        Assert.False(host.Secrets.ContainsKey("api-key"));
        Assert.False(sut.IsConfigured);
    }

    [Fact]
    public async Task SetApiKeyAsync_DoesNotConfigurePluginWhenStoreSecretFails()
    {
        var host = new TestPluginHostServices
        {
            StoreSecretException = new InvalidOperationException("store failed"),
        };
        var sut = new SonioxPlugin();
        await sut.ActivateAsync(host);

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.SetApiKeyAsync("soniox-key"));

        Assert.False(sut.IsConfigured);
        Assert.Null(sut.ApiKey);
        Assert.False(host.Secrets.ContainsKey("api-key"));
        Assert.Equal(0, host.NotifyCapabilitiesChangedCount);
    }

    [Fact]
    public async Task SetApiKeyAsync_KeepsExistingConfigurationWhenDeleteSecretFails()
    {
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        var sut = new SonioxPlugin();
        await sut.ActivateAsync(host);
        host.DeleteSecretException = new InvalidOperationException("delete failed");

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.SetApiKeyAsync(""));

        Assert.True(sut.IsConfigured);
        Assert.Equal("soniox-key", sut.ApiKey);
        Assert.Equal("soniox-key", host.Secrets["api-key"]);
        Assert.Equal(0, host.NotifyCapabilitiesChangedCount);
    }

    [Fact]
    public async Task ValidateApiKeyAsync_UsesModelsEndpointAndBearerHeader()
    {
        var handler = new CapturingHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://api.soniox.com/v1/models", request.RequestUri?.ToString());
            Assert.Equal("Bearer probe-key", request.Headers.Authorization?.ToString());
            return JsonResponse("""{ "models": [] }""");
        });

        using var httpClient = new HttpClient(handler);
        var sut = new SonioxPlugin(httpClient);

        Assert.True(await sut.ValidateApiKeyAsync(" probe-key "));
    }

    [Fact]
    public async Task ActivateAsync_UsesPersistedRegionEndpoint()
    {
        var handler = new CapturingHandler((request, _) =>
        {
            Assert.Equal("https://api.jp.soniox.com/v1/models", request.RequestUri?.ToString());
            return JsonResponse("{}");
        });
        var host = new TestPluginHostServices();
        host.SetSetting("region", "jp");
        using var httpClient = new HttpClient(handler);
        var sut = new SonioxPlugin(httpClient);
        await sut.ActivateAsync(host);

        Assert.Equal("jp", sut.RegionId);
        Assert.True(await sut.ValidateApiKeyAsync("probe-key"));
    }

    [Fact]
    public async Task ActivateAsync_FallsBackToUsForUnknownRegion()
    {
        var host = new TestPluginHostServices();
        host.SetSetting("region", "mars");
        var sut = new SonioxPlugin();
        await sut.ActivateAsync(host);

        Assert.Equal("us", sut.RegionId);
    }

    [Fact]
    public async Task SetRegion_PersistsRegionAndSwitchesEndpoint()
    {
        var handler = new CapturingHandler((request, _) =>
        {
            Assert.Equal("https://api.eu.soniox.com/v1/models", request.RequestUri?.ToString());
            return JsonResponse("{}");
        });
        var host = new TestPluginHostServices();
        using var httpClient = new HttpClient(handler);
        var sut = new SonioxPlugin(httpClient);
        await sut.ActivateAsync(host);

        sut.SetRegion("eu");

        Assert.Equal("eu", sut.RegionId);
        Assert.Equal("eu", host.GetSetting<string>("region"));
        Assert.Equal(0, host.NotifyCapabilitiesChangedCount);
        Assert.True(await sut.ValidateApiKeyAsync("probe-key"));
    }

    [Fact]
    public async Task DetectRegionAsync_ReturnsRegionWhereKeyAuthenticates()
    {
        var handler = new CapturingHandler((request, _) =>
            JsonResponse("{}", request.RequestUri?.Host == "api.jp.soniox.com"
                ? HttpStatusCode.OK : HttpStatusCode.Unauthorized));
        using var httpClient = new HttpClient(handler);
        var sut = new SonioxPlugin(httpClient);

        Assert.Equal("jp", await sut.DetectRegionAsync("probe-key"));
    }

    [Fact]
    public async Task DetectRegionAsync_ReturnsNullWhenNoRegionAccepts()
    {
        var seen = new List<string>();
        var handler = new CapturingHandler((request, _) =>
        {
            seen.Add(request.RequestUri!.Host);
            return JsonResponse("{}", HttpStatusCode.Unauthorized);
        });
        using var httpClient = new HttpClient(handler);
        var sut = new SonioxPlugin(httpClient);

        Assert.Null(await sut.DetectRegionAsync("probe-key"));
        Assert.Equal(["api.soniox.com", "api.eu.soniox.com", "api.jp.soniox.com", "api.in.soniox.com"], seen);
    }

    [Fact]
    public async Task DetectRegionAsync_ProbesSelectedRegionFirst()
    {
        var seen = new List<string>();
        var handler = new CapturingHandler((request, _) =>
        {
            seen.Add(request.RequestUri!.ToString());
            return JsonResponse("{}");
        });
        using var httpClient = new HttpClient(handler);
        var sut = new SonioxPlugin(httpClient);
        sut.SetRegion("jp");

        Assert.Equal("jp", await sut.DetectRegionAsync("probe-key"));
        Assert.Equal(["https://api.jp.soniox.com/v1/models"], seen);
    }

    [Fact]
    public async Task DetectRegionAsync_SkipsRegionWhoseProbeTimesOut()
    {
        var seen = new List<string>();
        var handler = new AsyncCapturingHandler(async (request, _, ct) =>
        {
            seen.Add(request.RequestUri!.Host);
            if (request.RequestUri.Host == "api.soniox.com")
                await Task.Delay(Timeout.Infinite, ct);
            return JsonResponse("{}");
        });
        using var httpClient = new HttpClient(handler);
        var sut = new SonioxPlugin(httpClient, regionProbeTimeout: TimeSpan.FromMilliseconds(50));

        Assert.Equal("eu", await sut.DetectRegionAsync("probe-key"));
        Assert.Equal(["api.soniox.com", "api.eu.soniox.com"], seen);
    }

    [Fact]
    public async Task DetectRegionAsync_PropagatesCallerCancellation()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new AsyncCapturingHandler(async (_, _, ct) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return JsonResponse("{}");
        });
        using var httpClient = new HttpClient(handler);
        var sut = new SonioxPlugin(httpClient);
        using var cts = new CancellationTokenSource();
        var detection = sut.DetectRegionAsync("probe-key", cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None);

        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => detection);
    }

    [Fact]
    public async Task ValidateAsync_SwitchesToRegionThatAcceptsKey()
    {
        var handler = new CapturingHandler((request, _) =>
            JsonResponse("{}", request.RequestUri?.Host == "api.jp.soniox.com"
                ? HttpStatusCode.OK : HttpStatusCode.Unauthorized));
        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        host.SetSetting("region", "eu");
        var sut = new SonioxPlugin(httpClient);
        await sut.ActivateAsync(host);

        var result = await sut.ValidateAsync();

        Assert.NotNull(result);
        Assert.True(result.IsSuccess);
        Assert.Equal("Settings.ApiKeyValidRegionSwitched", result.Message);
        Assert.Equal("jp", sut.RegionId);
        Assert.Equal("jp", host.GetSetting<string>("region"));
    }

    [Fact]
    public async Task ValidateAsync_ReportsRegionWhenSelectedRegionAccepts()
    {
        var handler = new CapturingHandler((request, _) =>
        {
            Assert.Equal("api.jp.soniox.com", request.RequestUri?.Host);
            return JsonResponse("{}");
        });
        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        host.SetSetting("region", "jp");
        var sut = new SonioxPlugin(httpClient);
        await sut.ActivateAsync(host);
        var writes = host.SetSettingCount;

        var result = await sut.ValidateAsync();

        Assert.NotNull(result);
        Assert.True(result.IsSuccess);
        Assert.Equal("Settings.ApiKeyValidRegion", result.Message);
        Assert.Equal(writes, host.SetSettingCount);
    }

    [Fact]
    public void GetSettingDefinitions_ExposeRegionDropdown()
    {
        var sut = new SonioxPlugin();

        var definitions = sut.GetSettingDefinitions();

        Assert.Equal(4, definitions.Count);
        Assert.Equal("region", definitions[1].Key);
        Assert.Equal(PluginSettingKind.Dropdown, definitions[1].Kind);
        Assert.Equal(["us", "eu", "jp", "in"], definitions[1].Options!.Select(option => option.Value));
    }

    [Fact]
    public async Task SetSettingValueAsync_RegionPersistsAndReadsBack()
    {
        var host = new TestPluginHostServices();
        var sut = new SonioxPlugin();
        await sut.ActivateAsync(host);

        await sut.SetSettingValueAsync("region", "in");

        Assert.Equal("in", await sut.GetSettingValueAsync("region"));
        Assert.Equal("in", host.GetSetting<string>("region"));
    }

    [Fact]
    public async Task TranscribeAsync_UsesSelectedRegionForEveryRequest()
    {
        var handler = new SonioxFlowHandler(_ => { }, expectedHost: "api.eu.soniox.com");
        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        host.SetSetting("region", "eu");
        var sut = new SonioxPlugin(httpClient, pollDelay: TimeSpan.Zero);
        await sut.ActivateAsync(host);

        var result = await sut.TranscribeAsync([1, 2, 3], "en", false, null, CancellationToken.None);
        await sut.LastCleanupTask;

        Assert.Equal("Hello", result.Text);
        Assert.Equal(["api.eu.soniox.com"], handler.DeletedHosts);
    }

    [Fact]
    public async Task Cleanup_UsesRegionSnapshotWhenRegionChangesMidTranscription()
    {
        SonioxPlugin sut = null!;
        // ReSharper disable once AccessToModifiedClosure -- the handler needs the plugin it is injected into; assigned once before any request
        var handler = new SonioxFlowHandler(_ => sut.SetRegion("jp"),
            _ => Task.FromResult(JsonResponse("{}", HttpStatusCode.InternalServerError)),
            expectedHost: "api.eu.soniox.com");
        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        host.SetSetting("region", "eu");
        sut = new SonioxPlugin(httpClient, pollDelay: TimeSpan.Zero);
        await sut.ActivateAsync(host);

        await sut.TranscribeAsync([1, 2, 3], "en", false, null, CancellationToken.None);
        await sut.LastCleanupTask;

        Assert.Equal("jp", sut.RegionId);
        Assert.Equal(["api.eu.soniox.com", "api.eu.soniox.com"], handler.DeletedHosts);
        Assert.Equal([
            "/v1/transcriptions/73d4357d-cad2-4338-a60d-ec6f2044f721",
            "/v1/files/84c32fc6-4fb5-4e7a-b656-b5ec70493753",
        ], handler.DeletedPaths);
    }

    [Fact]
    public async Task StartStreaming_UsesRegionalRealtimeEndpoint()
    {
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        host.SetSetting("region", "eu");
        using var httpClient = new HttpClient(new CapturingHandler((request, _) =>
            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}")));
        var sut = new SonioxPlugin(httpClient);
        await sut.ActivateAsync(host);

        Uri? connected = null;
        sut.ConnectStreaming = (_, realtimeUri, _, _, _, _) =>
        {
            connected = realtimeUri;
            throw new InvalidOperationException("connection captured");
        };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.StartStreamingWithLanguageHintsAsync(["de"], CancellationToken.None));
        Assert.Equal("wss://stt-rt.eu.soniox.com/transcribe-websocket", connected?.ToString());

        sut.SetRegion("in");
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.StartStreamingAsync(null, CancellationToken.None));
        Assert.Equal("wss://stt-rt.in.soniox.com/transcribe-websocket", connected?.ToString());

        var adapter = new SonioxWebSocketAdapter("key", connected!, SonioxModels.FallbackRealtimeModelId, []);
        var options = await adapter.GetConnectionOptionsAsync(CancellationToken.None);
        Assert.Equal(connected, options.Uri);
        Assert.Equal("Bearer key", options.Headers!["Authorization"]);
    }

    [Fact]
    public async Task ValidateAsync_KeepsRegionSavedWhileProbesWereRunning()
    {
        SonioxPlugin? plugin = null;
        var handler = new CapturingHandler((request, _) =>
        {
            // The first probe (the selected EU region) is answered after the user has saved
            // another region, so the detection result belongs to stale settings.
            // ReSharper disable once AccessToModifiedClosure -- the handler needs the plugin it is injected into; assigned once before any request
            if (request.RequestUri?.Host == "api.eu.soniox.com")
                plugin!.SetRegion("in");

            return JsonResponse("{}", request.RequestUri?.Host == "api.jp.soniox.com"
                ? HttpStatusCode.OK : HttpStatusCode.Unauthorized);
        });
        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        host.SetSetting("region", "eu");
        var sut = new SonioxPlugin(httpClient);
        plugin = sut;
        await sut.ActivateAsync(host);

        var result = await sut.ValidateAsync();

        Assert.NotNull(result);
        Assert.False(result.IsSuccess);
        Assert.Equal("Settings.SettingsChangedDuringProbe", result.Message);
        Assert.Equal("in", sut.RegionId);
        Assert.Equal("in", host.GetSetting<string>("region"));
    }

    [Fact]
    public async Task ValidateAsync_RejectsResultWhenKeyChangedDuringProbe()
    {
        SonioxPlugin? plugin = null;
        var handler = new AsyncCapturingHandler(async (request, _, _) =>
        {
            // ReSharper disable once AccessToModifiedClosure -- the handler needs the plugin it is injected into; assigned once before any request
            if (request.RequestUri?.Host == "api.eu.soniox.com")
                await plugin!.SetApiKeyAsync("replacement-key");

            return JsonResponse("{}");
        });
        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        host.SetSetting("region", "eu");
        var sut = new SonioxPlugin(httpClient);
        plugin = sut;
        await sut.ActivateAsync(host);

        var result = await sut.ValidateAsync();

        Assert.NotNull(result);
        Assert.False(result.IsSuccess);
        Assert.Equal("Settings.SettingsChangedDuringProbe", result.Message);
        Assert.Equal("eu", sut.RegionId);
    }

    [Fact]
    public async Task ValidateAsync_RejectsResultWhenKeyIsReplacedAndRestoredDuringProbe()
    {
        SonioxPlugin? plugin = null;
        var handler = new AsyncCapturingHandler(async (request, _, _) =>
        {
            if (request.RequestUri?.Host != "api.eu.soniox.com")
                return JsonResponse("{}");

            // The key reads the same as the probed one afterwards, but it was saved twice in
            // between, so comparing values alone would accept and commit a stale result.
            // ReSharper disable once AccessToModifiedClosure -- the handler needs the plugin it is injected into; assigned once before any request
            var target = plugin!;
            await target.SetApiKeyAsync("replacement-key");
            await target.SetApiKeyAsync("soniox-key");
            return JsonResponse("{}");
        });
        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        host.SetSetting("region", "eu");
        var sut = new SonioxPlugin(httpClient);
        plugin = sut;
        await sut.ActivateAsync(host);

        var result = await sut.ValidateAsync();

        Assert.NotNull(result);
        Assert.False(result.IsSuccess);
        Assert.Equal("Settings.SettingsChangedDuringProbe", result.Message);
        Assert.Equal("eu", sut.RegionId);
        Assert.Equal("soniox-key", sut.ApiKey);
    }

    [Fact]
    public async Task SetRegion_KeepsLiveRegionWhenPersistenceFails()
    {
        var host = new TestPluginHostServices { SetSettingException = new IOException("disk full") };
        var sut = new SonioxPlugin();
        await sut.ActivateAsync(host);

        Assert.Throws<IOException>(() => sut.SetRegion("eu"));
        Assert.Equal("us", sut.RegionId);

        host.SetSettingException = null;
        sut.SetRegion("eu");

        Assert.Equal("eu", sut.RegionId);
        Assert.Equal("eu", host.GetSetting<string>("region"));
    }

    [Fact]
    public void SettingsLocalization_AllLocalesExposeTheSameKeys()
    {
        var english = LoadLocalization("en");
        var keys = english.EnumerateObject().Select(property => property.Name).Order().ToArray();
        Assert.DoesNotContain("Settings.ApiKeyValid", keys);
        foreach (var language in (string[])["de", "es", "ru"])
        {
            var localized = LoadLocalization(language);
            Assert.Equal(keys, localized.EnumerateObject().Select(property => property.Name).Order().ToArray());
            Assert.NotEqual(english.GetProperty("Settings.Region").GetString(),
                localized.GetProperty("Settings.Region").GetString());
        }
    }

    [Fact]
    public Task TranscribeWithLanguageHintsAsync_PreservesOrderAndCleansUp() =>
        RunHintedAsyncFlowAsync((sut, hints) =>
            sut.TranscribeWithLanguageHintsAsync([1, 2, 3], hints, translate: false, prompt: null, CancellationToken.None));

    [Fact]
    public Task TranscribeStreamingWithLanguageHintsAsync_ForwardsEveryHintToTheBatchFlow() =>
        RunHintedAsyncFlowAsync((sut, hints) =>
            sut.TranscribeStreamingWithLanguageHintsAsync([1, 2, 3], hints, translate: false, prompt: null, static _ => true, CancellationToken.None));

    [Fact]
    public Task TranscribeWithLanguageHintsAsync_DoesNotClaimAHintWhenTokensCarryNoLanguage() =>
        RunHintedAsyncFlowAsync(
            (sut, hints) => sut.TranscribeWithLanguageHintsAsync([1, 2, 3], hints, translate: false, prompt: null, CancellationToken.None),
            tokensCarryLanguage: false,
            expectedDetectedLanguage: null);

    private static async Task RunHintedAsyncFlowAsync(
        Func<SonioxPlugin, IReadOnlyList<string>, Task<PluginTranscriptionResult>> transcribe,
        bool tokensCarryLanguage = true,
        string? expectedDetectedLanguage = "de")
    {
        var seen = new List<string>();
        var handler = new CapturingHandler((request, body) =>
        {
            seen.Add($"{request.Method} {request.RequestUri}");
            Assert.Equal("Bearer soniox-key", request.Headers.Authorization?.ToString());

            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/v1/files")
            {
                Assert.StartsWith("multipart/form-data", request.Content?.Headers.ContentType?.MediaType);
                Assert.NotNull(body);
                var multipartBody = Encoding.UTF8.GetString(body);
                Assert.Contains("name=file", multipartBody);
                Assert.Contains("filename=audio.wav", multipartBody);
                return JsonResponse("""{ "id": "84c32fc6-4fb5-4e7a-b656-b5ec70493753", "filename": "audio.wav", "size": 3 }""", HttpStatusCode.Created);
            }

            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/v1/transcriptions")
            {
                using var doc = JsonDocument.Parse(body ?? throw new InvalidOperationException("Missing body"));
                var root = doc.RootElement;
                Assert.Equal("stt-async-v6", root.GetProperty("model").GetString());
                Assert.True(root.GetProperty("enable_language_identification").GetBoolean());
                Assert.Equal("84c32fc6-4fb5-4e7a-b656-b5ec70493753", root.GetProperty("file_id").GetString());
                Assert.Equal(["de", "en"], root.GetProperty("language_hints").EnumerateArray().Select(e => e.GetString()!).ToArray());
                return JsonResponse("""{ "id": "73d4357d-cad2-4338-a60d-ec6f2044f721", "status": "queued" }""", HttpStatusCode.Created);
            }

            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath == "/v1/transcriptions/73d4357d-cad2-4338-a60d-ec6f2044f721")
            {
                var pollCount = seen.Count(item => item == "GET https://api.soniox.com/v1/transcriptions/73d4357d-cad2-4338-a60d-ec6f2044f721");
                return pollCount == 1
                    ? JsonResponse("""{ "id": "73d4357d-cad2-4338-a60d-ec6f2044f721", "status": "processing", "audio_duration_ms": 660000 }""")
                    : JsonResponse("""{ "id": "73d4357d-cad2-4338-a60d-ec6f2044f721", "status": "completed", "audio_duration_ms": 660000 }""");
            }

            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath == "/v1/transcriptions/73d4357d-cad2-4338-a60d-ec6f2044f721/transcript")
            {
                return JsonResponse("""
                    {
                      "id": "73d4357d-cad2-4338-a60d-ec6f2044f721",
                      "text": "Hallo Welt",
                      "tokens": [
                        { "text": "Hallo", "start_ms": 0, "end_ms": 500LANG },
                        { "text": " ", "start_ms": 500, "end_ms": 520LANG },
                        { "text": "Welt", "start_ms": 520, "end_ms": 1100LANG }
                      ]
                    }
                    """.Replace("LANG", tokensCarryLanguage ? ", \"language\": \"de\"" : string.Empty));
            }

            return request.Method == HttpMethod.Delete ? NoContentResponse()
                : throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        using var httpClient = new HttpClient(handler);
        var sut = new SonioxPlugin(httpClient, pollDelay: TimeSpan.Zero, maxPollAttempts: 3);
        await sut.ActivateAsync(host);

        var result = await transcribe(sut, [" de ", "en", "DE", ""]);
        await sut.LastCleanupTask;

        Assert.Equal("Hallo Welt", result.Text);
        Assert.Equal(expectedDetectedLanguage, result.DetectedLanguage);
        Assert.Equal(660.0, result.DurationSeconds);
        Assert.Equal(["Hallo Welt"], result.Segments.Select(s => s.Text).ToArray());
        Assert.Contains("DELETE https://api.soniox.com/v1/transcriptions/73d4357d-cad2-4338-a60d-ec6f2044f721", seen);
        Assert.DoesNotContain("DELETE https://api.soniox.com/v1/files/84c32fc6-4fb5-4e7a-b656-b5ec70493753", seen);
    }

    [Fact]
    public async Task TranscribeAsync_UsesAsyncTranscriptionFlowAndDeletesOnlyTranscription()
    {
        var seen = new List<string>();
        var handler = new CapturingHandler((request, body) =>
        {
            seen.Add($"{request.Method} {request.RequestUri}");
            Assert.Equal("Bearer soniox-key", request.Headers.Authorization?.ToString());

            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/v1/files")
            {
                Assert.StartsWith("multipart/form-data", request.Content?.Headers.ContentType?.MediaType);
                Assert.NotNull(body);
                var multipartBody = Encoding.UTF8.GetString(body);
                Assert.Contains("name=file", multipartBody);
                Assert.Contains("filename=audio.wav", multipartBody);
                return JsonResponse("""{ "id": "84c32fc6-4fb5-4e7a-b656-b5ec70493753", "filename": "audio.wav", "size": 3 }""", HttpStatusCode.Created);
            }

            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/v1/transcriptions")
            {
                using var doc = JsonDocument.Parse(body ?? throw new InvalidOperationException("Missing body"));
                var root = doc.RootElement;
                Assert.Equal("stt-async-v6", root.GetProperty("model").GetString());
                Assert.True(root.GetProperty("enable_language_identification").GetBoolean());
                Assert.Equal("84c32fc6-4fb5-4e7a-b656-b5ec70493753", root.GetProperty("file_id").GetString());
                Assert.Equal(["de"], root.GetProperty("language_hints").EnumerateArray().Select(e => e.GetString()!).ToArray());
                return JsonResponse("""{ "id": "73d4357d-cad2-4338-a60d-ec6f2044f721", "status": "queued" }""", HttpStatusCode.Created);
            }

            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath == "/v1/transcriptions/73d4357d-cad2-4338-a60d-ec6f2044f721")
            {
                var pollCount = seen.Count(item => item == "GET https://api.soniox.com/v1/transcriptions/73d4357d-cad2-4338-a60d-ec6f2044f721");
                return pollCount == 1
                    ? JsonResponse("""{ "id": "73d4357d-cad2-4338-a60d-ec6f2044f721", "status": "processing", "audio_duration_ms": 660000 }""")
                    : JsonResponse("""{ "id": "73d4357d-cad2-4338-a60d-ec6f2044f721", "status": "completed", "audio_duration_ms": 660000 }""");
            }

            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath == "/v1/transcriptions/73d4357d-cad2-4338-a60d-ec6f2044f721/transcript")
            {
                return JsonResponse("""
                    {
                      "id": "73d4357d-cad2-4338-a60d-ec6f2044f721",
                      "text": "Hallo Welt",
                      "tokens": [
                        { "text": "Hallo", "start_ms": 0, "end_ms": 500, "language": "de" },
                        { "text": " ", "start_ms": 500, "end_ms": 520, "language": "de" },
                        { "text": "Welt", "start_ms": 520, "end_ms": 1100, "language": "de" }
                      ]
                    }
                    """);
            }

            return request.Method == HttpMethod.Delete ? NoContentResponse()
                : throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        using var httpClient = new HttpClient(handler);
        var sut = new SonioxPlugin(httpClient, pollDelay: TimeSpan.Zero, maxPollAttempts: 3);
        await sut.ActivateAsync(host);

        var result = await sut.TranscribeAsync([1, 2, 3], "de", translate: false, prompt: null, CancellationToken.None);
        await sut.LastCleanupTask;

        Assert.Equal("Hallo Welt", result.Text);
        Assert.Equal("de", result.DetectedLanguage);
        Assert.Equal(660.0, result.DurationSeconds);
        // Tokens are now grouped into subtitle-sized segments rather than one cue per token.
        Assert.Equal(["Hallo Welt"], result.Segments.Select(s => s.Text).ToArray());
        Assert.Contains("DELETE https://api.soniox.com/v1/transcriptions/73d4357d-cad2-4338-a60d-ec6f2044f721", seen);
        Assert.DoesNotContain("DELETE https://api.soniox.com/v1/files/84c32fc6-4fb5-4e7a-b656-b5ec70493753", seen);
    }

    [Fact]
    public async Task TranscribeAsync_UsesInitialApiKeyForWholeAsyncFlow()
    {
        var seenAuthorizations = new List<string?>();
        SonioxPlugin? sut = null;
        var handler = new AsyncCapturingHandler(async (request, _, _) =>
        {
            seenAuthorizations.Add(request.Headers.Authorization?.ToString());

            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/v1/files")
            {
                // The handler is wired before `sut` is constructed below, so capturing the
                // mutable local is intentional: this clears the key mid-flow to prove the
                // async transcription pipeline keeps using the key captured at start.
                // ReSharper disable once AccessToModifiedClosure
                await sut!.SetApiKeyAsync("");
                return JsonResponse("""{ "id": "84c32fc6-4fb5-4e7a-b656-b5ec70493753" }""", HttpStatusCode.Created);
            }

            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/v1/transcriptions")
                return JsonResponse("""{ "id": "73d4357d-cad2-4338-a60d-ec6f2044f721", "status": "queued" }""", HttpStatusCode.Created);

            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath == "/v1/transcriptions/73d4357d-cad2-4338-a60d-ec6f2044f721")
                return JsonResponse("""{ "status": "completed", "audio_duration_ms": 1000 }""");

            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath == "/v1/transcriptions/73d4357d-cad2-4338-a60d-ec6f2044f721/transcript")
                return JsonResponse("""{ "text": "Hello", "tokens": [] }""");

            return request.Method == HttpMethod.Delete ? NoContentResponse()
                : throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "initial-key" } };
        using var httpClient = new HttpClient(handler);
        sut = new SonioxPlugin(httpClient, pollDelay: TimeSpan.Zero, maxPollAttempts: 2);
        await sut.ActivateAsync(host);

        var result = await sut.TranscribeAsync([1, 2, 3], "en", translate: false, prompt: null, CancellationToken.None);
        await sut.LastCleanupTask;

        Assert.Equal("Hello", result.Text);
        Assert.False(sut.IsConfigured);
        Assert.DoesNotContain("api-key", host.Secrets.Keys);
        Assert.All(seenAuthorizations, authorization => Assert.Equal("Bearer initial-key", authorization));
    }

    [Fact]
    public async Task TranscribeAsync_OmitsLanguageHintsWhenUnspecified()
    {
        var handler = new SonioxFlowHandler(createBody =>
        {
            using var doc = JsonDocument.Parse(createBody);
            Assert.False(doc.RootElement.TryGetProperty("language_hints", out _));
        });

        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        using var httpClient = new HttpClient(handler);
        var sut = new SonioxPlugin(httpClient, pollDelay: TimeSpan.Zero, maxPollAttempts: 2);
        await sut.ActivateAsync(host);

        var result = await sut.TranscribeAsync([1, 2, 3], null, translate: false, prompt: null, CancellationToken.None);
        await sut.LastCleanupTask;

        Assert.Equal("Hello", result.Text);
    }

    [Fact]
    public async Task TranscribeAsync_CarriesExplicitCanonicalLanguageHint()
    {
        var handler = new SonioxFlowHandler(createBody =>
        {
            using var doc = JsonDocument.Parse(createBody);
            Assert.Equal(
                "de-DE",
                doc.RootElement.GetProperty("language_hints")[0].GetString()
            );
        });

        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        using var httpClient = new HttpClient(handler);
        var sut = new SonioxPlugin(httpClient, pollDelay: TimeSpan.Zero, maxPollAttempts: 2);
        await sut.ActivateAsync(host);

        var result = await sut.TranscribeAsync([1, 2, 3], "de-DE", translate: false, prompt: null, CancellationToken.None);
        await sut.LastCleanupTask;

        Assert.Equal("Hello", result.Text);
        Assert.Equal("de-DE", result.DetectedLanguage);
    }

    [Fact]
    public async Task TranscribeAsync_RejectsTranslation()
    {
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        var sut = new SonioxPlugin();
        await sut.ActivateAsync(host);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.TranscribeAsync([1, 2, 3], "en", translate: true, prompt: null, CancellationToken.None));

        Assert.Contains("does not support translation", ex.Message);
    }

    [Fact]
    public async Task TranscribeAsync_StatusErrorIncludesDetailsAndFallsBackToFileDeleteAfterConflict()
    {
        var seen = new List<string>();
        var handler = new CapturingHandler((request, body) =>
        {
            seen.Add($"{request.Method} {request.RequestUri}");

            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/v1/files")
                return JsonResponse("""{ "id": "84c32fc6-4fb5-4e7a-b656-b5ec70493753" }""", HttpStatusCode.Created);

            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/v1/transcriptions")
                return JsonResponse("""{ "id": "73d4357d-cad2-4338-a60d-ec6f2044f721", "status": "queued" }""", HttpStatusCode.Created);

            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath == "/v1/transcriptions/73d4357d-cad2-4338-a60d-ec6f2044f721")
            {
                return JsonResponse("""
                    {
                      "status": "error",
                      "error_type": "invalid_audio",
                      "error_message": "Cannot decode audio",
                      "request_id": "req-1"
                    }
                    """);
            }

            if (request.Method == HttpMethod.Delete
                && request.RequestUri?.AbsolutePath == "/v1/transcriptions/73d4357d-cad2-4338-a60d-ec6f2044f721")
            {
                return JsonResponse(
                    """{ "error_type": "conflict", "message": "Transcription is still processing" }""",
                    HttpStatusCode.Conflict);
            }

            return request.Method == HttpMethod.Delete
                && request.RequestUri?.AbsolutePath == "/v1/files/84c32fc6-4fb5-4e7a-b656-b5ec70493753"
                    ? NoContentResponse()
                    : throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}; body={Encoding.UTF8.GetString(body ?? [])}");
        });

        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        using var httpClient = new HttpClient(handler);
        var sut = new SonioxPlugin(httpClient, pollDelay: TimeSpan.Zero, maxPollAttempts: 2);
        await sut.ActivateAsync(host);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.TranscribeAsync([1, 2, 3], "en", translate: false, prompt: null, CancellationToken.None));

        Assert.Contains("invalid_audio", ex.Message);
        Assert.Contains("Cannot decode audio", ex.Message);
        Assert.Contains("req-1", ex.Message);
        Assert.Contains("DELETE https://api.soniox.com/v1/transcriptions/73d4357d-cad2-4338-a60d-ec6f2044f721", seen);
        Assert.Contains("DELETE https://api.soniox.com/v1/files/84c32fc6-4fb5-4e7a-b656-b5ec70493753", seen);
        Assert.Contains(
            host.Logs,
            log => log.Level == PluginLogLevel.Warning
                && log.Message.Contains("409", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TranscribeAsync_HttpErrorIncludesSonioxDetails()
    {
        var handler = new CapturingHandler((_, _) =>
            JsonResponse("""
                {
                  "status_code": 401,
                  "error_type": "unauthenticated",
                  "message": "Incorrect API key",
                  "request_id": "req-unauth"
                }
                """, HttpStatusCode.Unauthorized));

        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        using var httpClient = new HttpClient(handler);
        var sut = new SonioxPlugin(httpClient);
        await sut.ActivateAsync(host);

        var ex = await Assert.ThrowsAsync<PluginRequestException>(() =>
            sut.TranscribeAsync([1, 2, 3], "en", translate: false, prompt: null, CancellationToken.None));

        Assert.Contains("unauthenticated", ex.Message);
        Assert.Contains("Incorrect API key", ex.Message);
        Assert.Contains("req-unauth", ex.Message);
    }

    [Fact]
    public async Task TranscribeAsync_PollTimeoutThrowsTimeoutException()
    {
        var handler = new CapturingHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/v1/files")
                return JsonResponse("""{ "id": "84c32fc6-4fb5-4e7a-b656-b5ec70493753" }""", HttpStatusCode.Created);

            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/v1/transcriptions")
                return JsonResponse("""{ "id": "73d4357d-cad2-4338-a60d-ec6f2044f721", "status": "queued" }""", HttpStatusCode.Created);

            return request.Method == HttpMethod.Delete
                ? NoContentResponse()
                : JsonResponse("""{ "status": "processing" }""");
        });

        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        using var httpClient = new HttpClient(handler);
        var sut = new SonioxPlugin(httpClient, pollDelay: TimeSpan.Zero, maxPollAttempts: 2);
        await sut.ActivateAsync(host);

        var ex = await Assert.ThrowsAsync<TimeoutException>(() =>
            sut.TranscribeAsync([1, 2, 3], "en", translate: false, prompt: null, CancellationToken.None));

        Assert.Contains("did not complete", ex.Message);
    }

    [Fact]
    public async Task TranscribeAsync_CleanupIsBoundedBySingleInjectedBudget()
    {
        var deleteStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deleteCanceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deletedPaths = new List<string>();
        var handler = new AsyncCapturingHandler(async (request, _, cancellationToken) =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/v1/files")
                return JsonResponse("""{ "id": "file-1" }""", HttpStatusCode.Created);

            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/v1/transcriptions")
                return JsonResponse("""{ "id": "transcription-1", "status": "queued" }""", HttpStatusCode.Created);

            if (request.Method == HttpMethod.Get
                && request.RequestUri?.AbsolutePath == "/v1/transcriptions/transcription-1")
            {
                return JsonResponse("""{ "status": "error", "error_message": "Primary failure" }""");
            }

            if (request.Method == HttpMethod.Delete)
            {
                deletedPaths.Add(request.RequestUri!.AbsolutePath);
                deleteStarted.TrySetResult(true);
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                finally
                {
                    if (cancellationToken.IsCancellationRequested)
                        deleteCanceled.TrySetResult(true);
                }

                return NoContentResponse();
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        using var httpClient = new HttpClient(handler);
        var sut = new SonioxPlugin(
            httpClient,
            pollDelay: TimeSpan.Zero,
            maxPollAttempts: 2,
            cleanupBudget: TimeSpan.FromMilliseconds(100));
        await sut.ActivateAsync(host);

        var transcriptionTask = sut.TranscribeAsync(
            [1, 2, 3],
            "en",
            translate: false,
            prompt: null,
            CancellationToken.None);

        await deleteStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => transcriptionTask.WaitAsync(TimeSpan.FromSeconds(5)));
        await deleteCanceled.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Contains("Primary failure", ex.Message);
        Assert.Equal(["/v1/transcriptions/transcription-1"], deletedPaths);
    }

    [Fact]
    public async Task TranscribeAsync_CancellationAfterResourceCreationSurfacesWithinCleanupBudget()
    {
        var pollStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupCanceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupTokenWasCanceledAtStart = false;
        var handler = new AsyncCapturingHandler(async (request, _, cancellationToken) =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/v1/files")
                return JsonResponse("""{ "id": "file-1" }""", HttpStatusCode.Created);

            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/v1/transcriptions")
                return JsonResponse("""{ "id": "transcription-1", "status": "queued" }""", HttpStatusCode.Created);

            if (request.Method == HttpMethod.Get
                && request.RequestUri?.AbsolutePath == "/v1/transcriptions/transcription-1")
            {
                pollStarted.TrySetResult(true);
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return JsonResponse("""{ "status": "completed" }""");
            }

            if (request.Method == HttpMethod.Delete
                && request.RequestUri?.AbsolutePath == "/v1/transcriptions/transcription-1")
            {
                cleanupTokenWasCanceledAtStart = cancellationToken.IsCancellationRequested;
                cleanupStarted.TrySetResult(true);
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                finally
                {
                    if (cancellationToken.IsCancellationRequested)
                        cleanupCanceled.TrySetResult(true);
                }

                return NoContentResponse();
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        using var httpClient = new HttpClient(handler);
        var sut = new SonioxPlugin(
            httpClient,
            pollDelay: TimeSpan.Zero,
            maxPollAttempts: 2,
            cleanupBudget: TimeSpan.FromMilliseconds(100));
        await sut.ActivateAsync(host);
        using var callerCts = new CancellationTokenSource();

        var transcriptionTask = sut.TranscribeAsync(
            [1, 2, 3],
            "en",
            translate: false,
            prompt: null,
            callerCts.Token);

        // ReSharper disable once MethodSupportsCancellation -- wall-clock hang guard; the only in-scope token is callerCts.Token (the token under test), not something to forward here.
        await pollStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        // ReSharper disable once MethodHasAsyncOverload -- synchronous Cancel must trip the token before the assertion; CancelAsync would defer it.
        callerCts.Cancel();
        // ReSharper disable once MethodSupportsCancellation -- wall-clock hang guard; forwarding callerCts.Token (already cancelled above) would throw immediately instead of awaiting cleanup start.
        await cleanupStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            // ReSharper disable once MethodSupportsCancellation -- wall-clock hang guard; forwarding callerCts.Token (already cancelled) would pre-empt the transcription task's own cancellation under test.
            () => transcriptionTask.WaitAsync(TimeSpan.FromSeconds(5)));
        // ReSharper disable once MethodSupportsCancellation -- wall-clock hang guard; forwarding callerCts.Token (already cancelled) would throw immediately instead of awaiting cleanup cancellation.
        await cleanupCanceled.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(cleanupTokenWasCanceledAtStart);
    }

    [Fact]
    public async Task TranscribeAsync_DeletesUploadedFileWhenTranscriptionCreationFails()
    {
        var deletedPaths = new List<string>();
        var handler = new CapturingHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/v1/files")
                return JsonResponse("""{ "id": "file-1" }""", HttpStatusCode.Created);

            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/v1/transcriptions")
            {
                return JsonResponse(
                    """{ "error_type": "invalid_request", "message": "Creation failed" }""",
                    HttpStatusCode.BadRequest);
            }

            if (request.Method == HttpMethod.Delete)
            {
                deletedPaths.Add(request.RequestUri!.AbsolutePath);
                return NoContentResponse();
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        using var httpClient = new HttpClient(handler);
        var sut = new SonioxPlugin(httpClient);
        await sut.ActivateAsync(host);

        var ex = await Assert.ThrowsAsync<PluginRequestException>(() =>
            sut.TranscribeAsync([1, 2, 3], "en", translate: false, prompt: null, CancellationToken.None));

        Assert.Contains("Creation failed", ex.Message);
        Assert.Equal(["/v1/files/file-1"], deletedPaths);
    }

    [Fact]
    public async Task TranscribeAsync_SuccessfulTranscriptionDeleteDoesNotDeleteFile()
    {
        var handler = new SonioxFlowHandler(_ => { });
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        using var httpClient = new HttpClient(handler);
        var sut = new SonioxPlugin(httpClient, pollDelay: TimeSpan.Zero, maxPollAttempts: 2);
        await sut.ActivateAsync(host);

        var result = await sut.TranscribeAsync(
            [1, 2, 3],
            "en",
            translate: false,
            prompt: null,
            CancellationToken.None);
        await sut.LastCleanupTask;

        Assert.Equal("Hello", result.Text);
        Assert.Equal(["/v1/transcriptions/73d4357d-cad2-4338-a60d-ec6f2044f721"], handler.DeletedPaths);
    }

    [Theory]
    [InlineData(150, 2000, 225)]
    [InlineData(1500, 2000, 2000)]
    [InlineData(2000, 2000, 2000)]
    [InlineData(0, 2000, 0)]
    public void NextPollDelay_GrowsByHalfAndCapsAtMaximum(int currentMs, int maxMs, int expectedMs)
    {
        Assert.Equal(
            TimeSpan.FromMilliseconds(expectedMs),
            SonioxPlugin.NextPollDelay(TimeSpan.FromMilliseconds(currentMs), TimeSpan.FromMilliseconds(maxMs)));
    }

    [Fact]
    public async Task TranscribeAsync_ReturnsBeforeSuccessfulCleanupCompletes()
    {
        var deleteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDelete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new SonioxFlowHandler(_ => { }, async cancellationToken =>
        {
            deleteStarted.SetResult();
            await releaseDelete.Task.WaitAsync(cancellationToken);
            return NoContentResponse();
        });
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        using var httpClient = new HttpClient(handler);
        var sut = new SonioxPlugin(httpClient, pollDelay: TimeSpan.Zero);
        await sut.ActivateAsync(host);

        try
        {
            var result = await sut.TranscribeAsync(
                [1, 2, 3], "en", translate: false, prompt: null, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(2));
            await deleteStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal("Hello", result.Text);
            Assert.False(releaseDelete.Task.IsCompleted);
            Assert.False(sut.LastCleanupTask.IsCompleted);
        }
        finally
        {
            releaseDelete.TrySetResult();
            await sut.LastCleanupTask;
        }

        Assert.Equal(["/v1/transcriptions/73d4357d-cad2-4338-a60d-ec6f2044f721"], handler.DeletedPaths);
    }

    [Fact]
    public async Task DeactivateAsync_WaitsForPendingBackgroundCleanup()
    {
        var deleteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDelete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new SonioxFlowHandler(_ => { }, async cancellationToken =>
        {
            deleteStarted.SetResult();
            await releaseDelete.Task.WaitAsync(cancellationToken);
            return NoContentResponse();
        });
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        using var httpClient = new HttpClient(handler);
        var sut = new SonioxPlugin(httpClient, pollDelay: TimeSpan.Zero);
        await sut.ActivateAsync(host);

        await sut.TranscribeAsync([1, 2, 3], "en", translate: false, prompt: null, CancellationToken.None);
        await deleteStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var deactivation = sut.DeactivateAsync();

        Assert.False(deactivation.IsCompleted);
        releaseDelete.SetResult();
        await deactivation.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(["/v1/transcriptions/73d4357d-cad2-4338-a60d-ec6f2044f721"], handler.DeletedPaths);
    }

    [Fact]
    public async Task DeactivateAsync_DrainsCleanupOfOverlappingTranscriptions()
    {
        var releaseDelete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new SonioxFlowHandler(_ => { }, async cancellationToken =>
        {
            await releaseDelete.Task.WaitAsync(cancellationToken);
            return NoContentResponse();
        });
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        using var httpClient = new HttpClient(handler);
        var sut = new SonioxPlugin(httpClient, pollDelay: TimeSpan.Zero);
        await sut.ActivateAsync(host);

        await sut.TranscribeAsync([1, 2, 3], "en", translate: false, prompt: null, CancellationToken.None);
        await sut.TranscribeAsync([4, 5, 6], "en", translate: false, prompt: null, CancellationToken.None);
        var deactivation = sut.DeactivateAsync();

        Assert.False(deactivation.IsCompleted);
        releaseDelete.SetResult();
        await deactivation.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(2, handler.DeletedPaths.Count(path => path.StartsWith("/v1/transcriptions/", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task DeactivateAsync_WaitsForCleanupRegisteredWhileDraining()
    {
        var firstDeleteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstDelete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondDeleteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondDelete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deleteCalls = 0;
        var handler = new SonioxFlowHandler(_ => { }, async cancellationToken =>
        {
            if (Interlocked.Increment(ref deleteCalls) == 1)
            {
                firstDeleteStarted.SetResult();
                await releaseFirstDelete.Task.WaitAsync(cancellationToken);
            }
            else
            {
                secondDeleteStarted.SetResult();
                await releaseSecondDelete.Task.WaitAsync(cancellationToken);
            }

            return NoContentResponse();
        });
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        using var httpClient = new HttpClient(handler);
        var sut = new SonioxPlugin(httpClient, pollDelay: TimeSpan.Zero);
        await sut.ActivateAsync(host);

        await sut.TranscribeAsync([1, 2, 3], "en", translate: false, prompt: null, CancellationToken.None);
        await firstDeleteStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var deactivation = sut.DeactivateAsync();
        await sut.TranscribeAsync([4, 5, 6], "en", translate: false, prompt: null, CancellationToken.None);

        releaseFirstDelete.SetResult();
        await secondDeleteStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(deactivation.IsCompleted);

        releaseSecondDelete.SetResult();
        await deactivation.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(2, handler.DeletedPaths.Count(path => path.StartsWith("/v1/transcriptions/", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task TranscribeAsync_BackgroundCleanupFailureIsLoggedNotThrown()
    {
        var handler = new SonioxFlowHandler(_ => { }, _ => Task.FromResult(JsonResponse(
            """{ "error_type": "internal_error", "message": "Cleanup failed" }""",
            HttpStatusCode.InternalServerError)));
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        using var httpClient = new HttpClient(handler);
        var sut = new SonioxPlugin(httpClient, pollDelay: TimeSpan.Zero);
        await sut.ActivateAsync(host);

        var result = await sut.TranscribeAsync(
            [1, 2, 3], "en", translate: false, prompt: null, CancellationToken.None);
        await sut.LastCleanupTask;

        Assert.Equal("Hello", result.Text);
        Assert.Contains(host.Logs, log => log.Level == PluginLogLevel.Warning
            && log.Message.Contains("500", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TranscribeAsync_FailurePathCleanupStaysSynchronous()
    {
        var handler = new SonioxFlowHandler(_ => { }, status: "error");
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        using var httpClient = new HttpClient(handler);
        var sut = new SonioxPlugin(httpClient, pollDelay: TimeSpan.Zero);
        await sut.ActivateAsync(host);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.TranscribeAsync([1, 2, 3], "en", translate: false, prompt: null, CancellationToken.None));

        Assert.Equal(["/v1/transcriptions/73d4357d-cad2-4338-a60d-ec6f2044f721"], handler.DeletedPaths);
    }

    private const string CatalogJson = """
        {
          "models": [
            { "id": "stt-rt-v5", "transcription_mode": "real_time" },
            { "id": "stt-async-v5", "transcription_mode": "async" },
            { "id": "stt-rt-v7", "transcription_mode": "real_time" },
            { "id": "stt-async-v7", "transcription_mode": "async" },
            { "id": "stt-rt-v10-preview", "transcription_mode": "real_time" },
            { "id": "stt-rt-v4", "aliased_model_id": "stt-rt-v5", "transcription_mode": "real_time" },
            { "id": "tts-rt-v2", "transcription_mode": "tts" }
          ]
        }
        """;

    [Fact]
    public void SonioxModels_FallBackToV6WithoutACatalog()
    {
        Assert.Equal("stt-rt-v6", SonioxModels.ResolveSttModelId(SonioxModels.Automatic, null, SonioxModels.RealtimeMode));
        Assert.Equal("stt-async-v6", SonioxModels.ResolveSttModelId(SonioxModels.Automatic, [], SonioxModels.AsyncMode));
    }

    [Fact]
    public void SonioxModels_AutomaticPicksNewestNonPreviewNonAliasModel()
    {
        var models = SonioxModels.ParseSttModels(CatalogJson);

        Assert.DoesNotContain(models, model => model.Id == "tts-rt-v2");
        Assert.Equal("stt-rt-v7", SonioxModels.PreferredSttModelId(models, SonioxModels.RealtimeMode));
        Assert.Equal("stt-async-v7", SonioxModels.PreferredSttModelId(models, SonioxModels.AsyncMode));
        Assert.Equal(["v7", "v5"], SonioxModels.SelectableVersions(models));
    }

    [Fact]
    public void SonioxModels_OrdersVersionsNumerically()
    {
        var models = SonioxModels.ParseSttModels("""
            { "models": [
              { "id": "stt-async-v9", "transcription_mode": "async" },
              { "id": "stt-async-v10", "transcription_mode": "async" }
            ] }
            """);

        Assert.Equal("stt-async-v10", SonioxModels.PreferredSttModelId(models, SonioxModels.AsyncMode));
    }

    [Fact]
    public void SonioxModels_MovingAliasWinsOverNewestVersion()
    {
        var models = SonioxModels.ParseSttModels("""
            { "models": [
              { "id": "stt-rt-v7", "transcription_mode": "real_time" },
              { "id": "stt-rt-latest", "aliased_model_id": "stt-rt-v6", "transcription_mode": "real_time" },
              { "id": "stt-async-v7", "transcription_mode": "async" },
              { "id": "stt-async-latest", "aliased_model_id": "stt-async-v8-preview", "transcription_mode": "async" }
            ] }
            """);

        Assert.Equal("stt-rt-latest", SonioxModels.PreferredSttModelId(models, SonioxModels.RealtimeMode));
        Assert.Equal("stt-async-v7", SonioxModels.PreferredSttModelId(models, SonioxModels.AsyncMode));
    }

    [Theory]
    [InlineData(null, "automatic")]
    [InlineData("", "automatic")]
    [InlineData("automatic", "automatic")]
    [InlineData("v5", "v5")]
    [InlineData(" stt-rt-v5 ", "v5")]
    [InlineData("stt-async-v5", "v5")]
    [InlineData("Not a version!", "automatic")]
    public void SonioxModels_NormalizeSelectionReadsFullModelIdsAsVersions(string? stored, string expected)
    {
        Assert.Equal(expected, SonioxModels.NormalizeSelection(stored));
    }

    [Fact]
    public void SonioxModels_PinnedVersionResolvesBothModes()
    {
        Assert.Equal("stt-rt-v5", SonioxModels.ResolveSttModelId("v5", null, SonioxModels.RealtimeMode));
        Assert.Equal("stt-async-v5", SonioxModels.ResolveSttModelId("v5", null, SonioxModels.AsyncMode));
    }

    [Fact]
    public async Task ValidateAsync_CachesProbedModelListAndTranscriptionUsesNewestModel()
    {
        string? createdModel = null;
        using var flow = new HttpMessageInvoker(new SonioxFlowHandler(body =>
        {
            using var doc = JsonDocument.Parse(body);
            createdModel = doc.RootElement.GetProperty("model").GetString();
        }));
        var handler = new AsyncCapturingHandler(async (request, _, ct) =>
            request.RequestUri?.AbsolutePath == "/v1/models"
                ? JsonResponse(CatalogJson)
                // ReSharper disable once AccessToDisposedClosure -- the handler only runs inside the awaited calls below, before flow is disposed.
                : await flow.SendAsync(request, ct));
        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        var sut = new SonioxPlugin(httpClient, pollDelay: TimeSpan.Zero, maxPollAttempts: 2);
        await sut.ActivateAsync(host);

        var result = await sut.ValidateAsync();
        await sut.TranscribeAsync([1, 2, 3], null, translate: false, prompt: null, CancellationToken.None);
        await sut.LastCleanupTask;

        Assert.True(result!.IsSuccess);
        Assert.Equal("stt-async-v7", createdModel);
        Assert.Equal("us", host.GetSetting<SonioxCatalog>(SonioxPlugin.CatalogSettingKey)?.Region);

        // A restart restores the cached list without asking Soniox again.
        var restarted = new SonioxPlugin(httpClient);
        await restarted.ActivateAsync(host);
        Assert.Equal("stt-rt-v7", restarted.CaptureSettings().RealtimeModelId);
    }

    [Fact]
    public async Task ValidateAsync_KeepsCachedListWhenProbeBodyIsNotAModelList()
    {
        var handler = new CapturingHandler((_, _) => JsonResponse("{}"));
        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        host.SetSetting(SonioxPlugin.CatalogSettingKey, new SonioxCatalog(
            "us", DateTimeOffset.UnixEpoch, [new SonioxSttModel("stt-async-v7", null, SonioxModels.AsyncMode)]));
        var sut = new SonioxPlugin(httpClient);
        await sut.ActivateAsync(host);

        var result = await sut.ValidateAsync();

        Assert.True(result!.IsSuccess);
        Assert.Equal("stt-async-v7", sut.CaptureSettings().AsyncModelId);
    }

    [Fact]
    public async Task CatalogFromAnotherRegionIsIgnored()
    {
        var host = new TestPluginHostServices();
        host.SetSetting(SonioxPlugin.CatalogSettingKey, new SonioxCatalog(
            "eu", DateTimeOffset.UnixEpoch, SonioxModels.ParseSttModels(CatalogJson)));
        var sut = new SonioxPlugin();
        await sut.ActivateAsync(host);

        Assert.Equal("stt-async-v6", sut.CaptureSettings().AsyncModelId);

        sut.SetRegion("eu");
        Assert.Equal("stt-async-v7", sut.CaptureSettings().AsyncModelId);
    }

    [Fact]
    public async Task ActivateAsync_IgnoresDamagedCatalogAndModelSettings()
    {
        var host = new TestPluginHostServices();
        host.SetSetting(SonioxPlugin.CatalogSettingKey, "not a catalog");
        host.SetSetting(SonioxPlugin.ModelSettingKey, 42);
        var sut = new SonioxPlugin();

        await sut.ActivateAsync(host);

        Assert.Null(sut.CurrentCatalog);
        Assert.Equal(SonioxModels.Automatic, sut.ModelSelection);
    }

    [Fact]
    public async Task ModelSetting_PinsVersionForRecordingsAndLiveText()
    {
        string? createdModel = null;
        var handler = new SonioxFlowHandler(body =>
        {
            using var doc = JsonDocument.Parse(body);
            createdModel = doc.RootElement.GetProperty("model").GetString();
        });
        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        var sut = new SonioxPlugin(httpClient, pollDelay: TimeSpan.Zero, maxPollAttempts: 2);
        await sut.ActivateAsync(host);
        string? streamingModel = null;
        sut.ConnectStreaming = (_, _, model, _, _, _) =>
        {
            streamingModel = model;
            throw new InvalidOperationException("connection captured");
        };

        await sut.SetSettingValueAsync(SonioxPlugin.ModelSettingKey, "stt-rt-v5");
        await sut.TranscribeAsync([1, 2, 3], null, translate: false, prompt: null, CancellationToken.None);
        await sut.LastCleanupTask;
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.StartStreamingAsync(null, CancellationToken.None));

        Assert.Equal("v5", await sut.GetSettingValueAsync(SonioxPlugin.ModelSettingKey));
        Assert.Equal("v5", host.GetSetting<string>(SonioxPlugin.ModelSettingKey));
        Assert.Equal("stt-async-v5", createdModel);
        Assert.Equal("stt-rt-v5", streamingModel);
    }

    [Fact]
    public async Task GetSettingDefinitions_OffersAutomaticAndCachedVersions()
    {
        var host = new TestPluginHostServices();
        host.SetSetting(SonioxPlugin.CatalogSettingKey, new SonioxCatalog(
            "us", DateTimeOffset.UnixEpoch, SonioxModels.ParseSttModels(CatalogJson)));
        var sut = new SonioxPlugin();
        await sut.ActivateAsync(host);

        var model = sut.GetSettingDefinitions().Single(definition => definition.Key == SonioxPlugin.ModelSettingKey);

        Assert.Equal(PluginSettingKind.Dropdown, model.Kind);
        Assert.Equal(["automatic", "v7", "v5"], model.Options!.Select(option => option.Value));
        Assert.Equal("Settings.ModelAutomatic", model.Options![0].Label);
    }

    [Fact]
    public async Task GetSettingDefinitions_OffersOnlyAutomaticWhenNoVersionCoversBothModes()
    {
        var host = new TestPluginHostServices();
        host.SetSetting(SonioxPlugin.CatalogSettingKey, new SonioxCatalog(
            "us", DateTimeOffset.UnixEpoch, [new SonioxSttModel("stt-rt-v7", null, SonioxModels.RealtimeMode)]));
        var sut = new SonioxPlugin();
        await sut.ActivateAsync(host);

        var model = sut.GetSettingDefinitions().Single(definition => definition.Key == SonioxPlugin.ModelSettingKey);

        Assert.Equal(["automatic"], model.Options!.Select(option => option.Value));
    }

    [Fact]
    public void GetSettingDefinitions_OffersV6PinWithoutACatalog()
    {
        var model = new SonioxPlugin().GetSettingDefinitions().Single(definition => definition.Key == SonioxPlugin.ModelSettingKey);

        Assert.Equal(["automatic", "v6"], model.Options!.Select(option => option.Value));
    }

    [Fact]
    public async Task RefreshModelsAction_CachesSelectedRegionsList()
    {
        var handler = new CapturingHandler((request, _) =>
        {
            Assert.Equal("https://api.jp.soniox.com/v1/models", request.RequestUri?.ToString());
            Assert.Equal("Bearer soniox-key", request.Headers.Authorization?.ToString());
            return JsonResponse(CatalogJson);
        });
        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        host.SetSetting("region", "jp");
        var sut = new SonioxPlugin(httpClient);
        await sut.ActivateAsync(host);

        var action = Assert.Single(sut.GetSettingsActions());
        var result = await sut.ExecuteSettingsActionAsync(action.Id, CancellationToken.None);

        Assert.True(action.IsEnabled);
        Assert.True(result.IsSuccess);
        Assert.Equal("Settings.ModelsRefreshed", result.Message);
        Assert.Equal("jp", sut.CurrentCatalog?.Region);
        Assert.Equal("stt-rt-v7", sut.CaptureSettings().RealtimeModelId);
    }

    [Fact]
    public async Task RefreshModelsAction_ReportsFailuresWithoutClearingCache()
    {
        var handler = new CapturingHandler((_, _) => JsonResponse("""{ "error_message": "bad key" }""", HttpStatusCode.Unauthorized));
        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        host.SetSetting(SonioxPlugin.CatalogSettingKey, new SonioxCatalog(
            "us", DateTimeOffset.UnixEpoch, SonioxModels.ParseSttModels(CatalogJson)));
        var sut = new SonioxPlugin(httpClient);
        await sut.ActivateAsync(host);

        var result = await sut.ExecuteSettingsActionAsync(SonioxPlugin.RefreshModelsActionId, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Contains("bad key", result.Message);
        Assert.Equal("stt-async-v7", sut.CaptureSettings().AsyncModelId);
    }

    [Fact]
    public async Task RefreshModelsAction_RequiresApiKey()
    {
        var sut = new SonioxPlugin();
        await sut.ActivateAsync(new TestPluginHostServices());

        var result = await sut.ExecuteSettingsActionAsync(SonioxPlugin.RefreshModelsActionId, CancellationToken.None);

        Assert.False(Assert.Single(sut.GetSettingsActions()).IsEnabled);
        Assert.False(result.IsSuccess);
    }

    [Fact]
    public async Task RefreshModelsAction_DropsListFetchedWithReplacedKey()
    {
        SonioxPlugin? sut = null;
        var handler = new AsyncCapturingHandler(async (_, _, _) =>
        {
            // ReSharper disable once AccessToModifiedClosure
            await sut!.SetApiKeyAsync("other-key");
            return JsonResponse(CatalogJson);
        });
        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        sut = new SonioxPlugin(httpClient);
        await sut.ActivateAsync(host);

        var result = await sut.ExecuteSettingsActionAsync(SonioxPlugin.RefreshModelsActionId, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("Settings.SettingsChangedDuringProbe", result.Message);
        Assert.Null(sut.CurrentCatalog);
    }

    [Fact]
    public async Task BackgroundRefresh_LoadsMissingListOnceAndRefreshesAfterADay()
    {
        var modelRequests = 0;
        using var flow = new HttpMessageInvoker(new SonioxFlowHandler(static _ => { }));
        var handler = new AsyncCapturingHandler(async (request, _, ct) =>
        {
            if (request.RequestUri?.AbsolutePath != "/v1/models")
                // ReSharper disable once AccessToDisposedClosure -- the handler only runs inside the awaited calls below, before flow is disposed.
                return await flow.SendAsync(request, ct);

            Interlocked.Increment(ref modelRequests);
            return JsonResponse(CatalogJson);
        });
        using var httpClient = new HttpClient(handler);
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 11, 21, 0, 0, 0, TimeSpan.Zero));
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        var sut = new SonioxPlugin(
            httpClient, pollDelay: TimeSpan.Zero, maxPollAttempts: 2, timeProvider: time, backgroundCatalogRefresh: true);
        await sut.ActivateAsync(host);

        await sut.TranscribeAsync([1, 2, 3], null, translate: false, prompt: null, CancellationToken.None);
        await sut.CatalogRefreshTask;
        await sut.TranscribeAsync([1, 2, 3], null, translate: false, prompt: null, CancellationToken.None);
        await sut.CatalogRefreshTask;

        Assert.Equal(1, modelRequests);
        Assert.Equal("stt-async-v7", sut.CaptureSettings().AsyncModelId);
        Assert.Equal(1, host.NotifyCapabilitiesChangedCount);

        time.Now += TimeSpan.FromHours(24);
        await sut.TranscribeAsync([1, 2, 3], null, translate: false, prompt: null, CancellationToken.None);
        await sut.CatalogRefreshTask;
        await sut.LastCleanupTask;

        Assert.Equal(2, modelRequests);
    }

    [Fact]
    public async Task BackgroundRefresh_WaitsBeforeRetryingAFailure()
    {
        var modelRequests = 0;
        using var flow = new HttpMessageInvoker(new SonioxFlowHandler(static _ => { }));
        var handler = new AsyncCapturingHandler(async (request, _, ct) =>
        {
            if (request.RequestUri?.AbsolutePath != "/v1/models")
                // ReSharper disable once AccessToDisposedClosure -- the handler only runs inside the awaited calls below, before flow is disposed.
                return await flow.SendAsync(request, ct);

            Interlocked.Increment(ref modelRequests);
            return JsonResponse("{}", HttpStatusCode.InternalServerError);
        });
        using var httpClient = new HttpClient(handler);
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 11, 21, 0, 0, 0, TimeSpan.Zero));
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        var sut = new SonioxPlugin(
            httpClient, pollDelay: TimeSpan.Zero, maxPollAttempts: 2, timeProvider: time, backgroundCatalogRefresh: true);
        await sut.ActivateAsync(host);

        await sut.TranscribeAsync([1, 2, 3], null, translate: false, prompt: null, CancellationToken.None);
        await sut.CatalogRefreshTask;
        await sut.TranscribeAsync([1, 2, 3], null, translate: false, prompt: null, CancellationToken.None);
        await sut.CatalogRefreshTask;
        Assert.Equal(1, modelRequests);
        Assert.Contains(host.Logs, log => log.Message.StartsWith("Soniox model list refresh failed", StringComparison.Ordinal));

        time.Now += SonioxPlugin.s_catalogRetryDelay;
        await sut.TranscribeAsync([1, 2, 3], null, translate: false, prompt: null, CancellationToken.None);
        await sut.CatalogRefreshTask;
        await sut.LastCleanupTask;

        Assert.Equal(2, modelRequests);
        Assert.Equal("stt-async-v6", sut.CaptureSettings().AsyncModelId);
    }

    [Theory]
    [InlineData("region", "eu")]
    [InlineData("api-key", "other-key")]
    public async Task BackgroundRefresh_RetriesAtOnceWhenSettingsChangeAfterAFailure(string settingKey, string value)
    {
        var modelRequests = 0;
        using var flow = new HttpMessageInvoker(new SonioxFlowHandler(static _ => { }));
        var handler = new AsyncCapturingHandler(async (request, _, ct) =>
        {
            if (request.RequestUri?.AbsolutePath != "/v1/models")
                // ReSharper disable once AccessToDisposedClosure -- the handler only runs inside the awaited calls below, before flow is disposed.
                return await flow.SendAsync(request, ct);

            // The first list request fails; the one made with the changed setting succeeds.
            return Interlocked.Increment(ref modelRequests) == 1
                ? JsonResponse("{}", HttpStatusCode.InternalServerError)
                : JsonResponse(CatalogJson);
        });
        using var httpClient = new HttpClient(handler);
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 11, 21, 0, 0, 0, TimeSpan.Zero));
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        var sut = new SonioxPlugin(
            httpClient, pollDelay: TimeSpan.Zero, maxPollAttempts: 2, timeProvider: time, backgroundCatalogRefresh: true);
        await sut.ActivateAsync(host);

        await sut.TranscribeAsync([1, 2, 3], null, translate: false, prompt: null, CancellationToken.None);
        await sut.CatalogRefreshTask;
        await sut.SetSettingValueAsync(settingKey, value);
        await sut.TranscribeAsync([1, 2, 3], null, translate: false, prompt: null, CancellationToken.None);
        await sut.CatalogRefreshTask;
        await sut.LastCleanupTask;

        Assert.Equal(2, modelRequests);
        Assert.Equal("stt-async-v7", sut.CaptureSettings().AsyncModelId);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.OK)]
    public async Task BackgroundRefresh_IgnoresFailureOfARefreshStartedWithEarlierSettings(HttpStatusCode firstStatus)
    {
        SonioxPlugin? sut = null;
        var modelRequests = 0;
        using var flow = new HttpMessageInvoker(new SonioxFlowHandler(static _ => { }));
        var handler = new AsyncCapturingHandler(async (request, _, ct) =>
        {
            if (request.RequestUri?.AbsolutePath != "/v1/models")
                // ReSharper disable once AccessToDisposedClosure -- the handler only runs inside the awaited calls below, before flow is disposed.
                return await flow.SendAsync(request, ct);

            if (Interlocked.Increment(ref modelRequests) > 1)
                return JsonResponse(CatalogJson);

            // The region changes while the first list request is in flight; that request then
            // fails outright (500) or returns a list the plugin drops as stale (200).
            // ReSharper disable once AccessToModifiedClosure
            sut!.SetRegion("eu");
            return firstStatus == HttpStatusCode.OK
                ? JsonResponse(CatalogJson)
                : JsonResponse("{}", firstStatus);
        });
        using var httpClient = new HttpClient(handler);
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 11, 21, 0, 0, 0, TimeSpan.Zero));
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        sut = new SonioxPlugin(
            httpClient, pollDelay: TimeSpan.Zero, maxPollAttempts: 2, timeProvider: time, backgroundCatalogRefresh: true);
        await sut.ActivateAsync(host);

        await sut.TranscribeAsync([1, 2, 3], null, translate: false, prompt: null, CancellationToken.None);
        await sut.CatalogRefreshTask;
        await sut.TranscribeAsync([1, 2, 3], null, translate: false, prompt: null, CancellationToken.None);
        await sut.CatalogRefreshTask;
        await sut.LastCleanupTask;

        Assert.Equal(2, modelRequests);
        Assert.Equal("eu", sut.CurrentCatalog?.Region);
    }

    [Fact]
    public async Task Activation_LoadsAStaleListWithoutWaitingForADictation()
    {
        var clock = new SteppingClock(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));
        var catalogHosts = new List<string>();
        using var sut = CreateRefreshingPlugin(clock, catalogHosts, out var host);

        await sut.ActivateAsync(host);
        await sut.CatalogRefreshTask;

        Assert.Equal(["api.soniox.com"], catalogHosts);
        Assert.Equal(clock.GetUtcNow(), sut.CurrentCatalog?.FetchedAt);
        Assert.Equal("stt-async-v7", sut.CaptureSettings().AsyncModelId);
    }

    [Fact]
    public async Task Activation_WithAListFromToday_MakesNoRequest()
    {
        var clock = new SteppingClock(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));
        var catalogHosts = new List<string>();
        using var sut = CreateRefreshingPlugin(clock, catalogHosts, out var host);
        host.SetSetting(SonioxPlugin.CatalogSettingKey, FreshCatalog("us", clock.GetUtcNow() - TimeSpan.FromHours(23)));

        await sut.ActivateAsync(host);
        await sut.CatalogRefreshTask;

        Assert.Empty(catalogHosts);
    }

    [Fact]
    public async Task RegionChange_LoadsTheNewRegionsListRightAway()
    {
        var clock = new SteppingClock(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));
        var catalogHosts = new List<string>();
        using var sut = CreateRefreshingPlugin(clock, catalogHosts, out var host);
        host.SetSetting(SonioxPlugin.CatalogSettingKey, FreshCatalog("us", clock.GetUtcNow()));
        await sut.ActivateAsync(host);

        await sut.SetSettingValueAsync("region", "eu");
        await sut.CatalogRefreshTask;

        Assert.Equal(["api.eu.soniox.com"], catalogHosts);
        Assert.Equal("eu", sut.CurrentCatalog?.Region);
    }

    [Fact]
    public async Task KeyChange_LoadsTheListRightAwayEvenWhenItIsFresh()
    {
        var clock = new SteppingClock(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));
        var catalogHosts = new List<string>();
        using var sut = CreateRefreshingPlugin(clock, catalogHosts, out var host);
        host.SetSetting(SonioxPlugin.CatalogSettingKey, FreshCatalog("us", clock.GetUtcNow()));
        await sut.ActivateAsync(host);

        await sut.SetApiKeyAsync("other-key");
        await sut.CatalogRefreshTask;

        Assert.Equal(["api.soniox.com"], catalogHosts);
        Assert.Equal("stt-async-v7", sut.CaptureSettings().AsyncModelId);
    }

    [Fact]
    public async Task HourlyCheck_ReloadsAListThatAgedWhileActive_AndStopsOnDeactivation()
    {
        var clock = new SteppingClock(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));
        var catalogHosts = new List<string>();
        using var sut = CreateRefreshingPlugin(clock, catalogHosts, out var host);
        host.SetSetting(SonioxPlugin.CatalogSettingKey, FreshCatalog("us", clock.GetUtcNow() - TimeSpan.FromHours(23.5)));

        await sut.ActivateAsync(host);
        await sut.CatalogRefreshTask;
        Assert.Empty(catalogHosts);
        Assert.Equal(1, clock.ActiveTimerCount);

        clock.Advance(TimeSpan.FromHours(1));
        await sut.CatalogRefreshTask;
        Assert.Equal(["api.soniox.com"], catalogHosts);

        await sut.DeactivateAsync();
        Assert.Equal(0, clock.ActiveTimerCount);
    }

    [Fact]
    public async Task Deactivation_DropsAListThatArrivesLate()
    {
        var clock = new SteppingClock(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new AsyncCapturingHandler(async (_, _, _) =>
        {
            started.TrySetResult();
            // Ignores cancellation, so the list arrives after deactivation.
            await release.Task;
            return JsonResponse(CatalogJson);
        });
        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        var sut = new SonioxPlugin(
            httpClient, pollDelay: TimeSpan.Zero, maxPollAttempts: 2, timeProvider: clock, backgroundCatalogRefresh: true);
        await sut.ActivateAsync(host);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var deactivation = sut.DeactivateAsync();
        release.TrySetResult();
        await deactivation.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Null(sut.CurrentCatalog);
        Assert.Null(host.GetSetting<SonioxCatalog>(SonioxPlugin.CatalogSettingKey));
    }

    [Fact]
    public async Task HourlyCheck_DoesNotStartASecondRefreshWhileTheManualRequestIsPending()
    {
        var clock = new SteppingClock(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        var handler = new AsyncCapturingHandler(async (_, _, ct) =>
        {
            if (Interlocked.Increment(ref requests) > 1)
                return JsonResponse(CatalogJson);

            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            return JsonResponse(CatalogJson);
        });
        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        host.SetSetting(SonioxPlugin.CatalogSettingKey, FreshCatalog("us", clock.GetUtcNow() - TimeSpan.FromHours(23.5)));
        using var sut = new SonioxPlugin(
            httpClient, pollDelay: TimeSpan.Zero, maxPollAttempts: 2, timeProvider: clock, backgroundCatalogRefresh: true);
        await sut.ActivateAsync(host);

        var manual = sut.RefreshCatalogAsync(CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromHours(1));
        await sut.CatalogRefreshTask.WaitAsync(TimeSpan.FromSeconds(10));
        release.TrySetResult();
        await manual;

        Assert.Equal(1, requests);
        clock.Advance(TimeSpan.FromHours(24));
        await sut.CatalogRefreshTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task RefreshModelsAction_KeepsItsListWhenAnOlderBackgroundListArrivesLater()
    {
        var clock = new SteppingClock(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));
        var backgroundStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBackground = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        var handler = new AsyncCapturingHandler(async (_, _, _) =>
        {
            if (Interlocked.Increment(ref requests) > 1)
                return JsonResponse(CatalogJson);

            backgroundStarted.TrySetResult();
            // Ignores cancellation, so the activation's list arrives after the button's.
            await releaseBackground.Task;
            return JsonResponse("""
                { "models": [
                  { "id": "stt-rt-v6", "transcription_mode": "real_time" },
                  { "id": "stt-async-v6", "transcription_mode": "async" }
                ] }
                """);
        });
        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        using var sut = new SonioxPlugin(
            httpClient, pollDelay: TimeSpan.Zero, maxPollAttempts: 2, timeProvider: clock, backgroundCatalogRefresh: true);
        await sut.ActivateAsync(host);
        var backgroundRefresh = sut.CatalogRefreshTask;
        await backgroundStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var result = await sut.ExecuteSettingsActionAsync(SonioxPlugin.RefreshModelsActionId, CancellationToken.None);
        releaseBackground.TrySetResult();
        await backgroundRefresh.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(result.IsSuccess);
        Assert.Equal("stt-async-v7", sut.CaptureSettings().AsyncModelId);
        var saved = host.GetSetting<SonioxCatalog>(SonioxPlugin.CatalogSettingKey);
        Assert.Contains(saved!.SttModels, model => model.Id == "stt-async-v7");
    }

    private static SonioxPlugin CreateRefreshingPlugin(
        SteppingClock clock, List<string> catalogHosts, out TestPluginHostServices host)
    {
        var handler = new AsyncCapturingHandler((request, _, _) =>
        {
            lock (catalogHosts)
                catalogHosts.Add(request.RequestUri!.Host);
            return Task.FromResult(JsonResponse(CatalogJson));
        });
        host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        return new SonioxPlugin(
            new HttpClient(handler), pollDelay: TimeSpan.Zero, maxPollAttempts: 2, timeProvider: clock,
            backgroundCatalogRefresh: true);
    }

    private static SonioxCatalog FreshCatalog(string region, DateTimeOffset fetchedAt) =>
        new(region, fetchedAt,
        [
            new SonioxSttModel("stt-rt-v6", null, SonioxModels.RealtimeMode),
            new SonioxSttModel("stt-async-v6", null, SonioxModels.AsyncMode),
        ]);

    private sealed class ManualTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static SonioxSession.SonioxMessage Final(string text) =>
        new([new SonioxSession.SonioxToken(text, true)], Finished: false);

    private static JsonElement LoadManifest()
    {
        var basePath = Path.GetFullPath(AppContext.BaseDirectory);
        var relativeManifestPath = Path.Join(
            "..", "..", "..", "..", "..",
            "plugins", "TypeWhisper.Plugin.Soniox", "manifest.json");
        var manifestPath = Path.GetFullPath(relativeManifestPath, basePath);
        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        return doc.RootElement.Clone();
    }

    private static JsonElement LoadLocalization(string language)
    {
        var basePath = Path.GetFullPath(AppContext.BaseDirectory);
        var relativeLocalizationPath = Path.Join(
            "..", "..", "..", "..", "..",
            "plugins", "TypeWhisper.Plugin.Soniox", "Localization", $"{language}.json");
        var localizationPath = Path.GetFullPath(relativeLocalizationPath, basePath);
        using var doc = JsonDocument.Parse(File.ReadAllText(localizationPath));
        return doc.RootElement.Clone();
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode statusCode = HttpStatusCode.OK) =>
        new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private static HttpResponseMessage NoContentResponse() =>
        new(HttpStatusCode.NoContent);

    private sealed class SonioxFlowHandler(
        Action<string> inspectCreateBody,
        Func<CancellationToken, Task<HttpResponseMessage>>? deleteResponder = null,
        string status = "completed",
        string? expectedHost = null) : HttpMessageHandler
    {
        public List<string> DeletedPaths { get; } = [];
        public List<string> DeletedHosts { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (expectedHost is not null)
                Assert.Equal(expectedHost, request.RequestUri?.Host);

            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/v1/files")
                return JsonResponse("""{ "id": "84c32fc6-4fb5-4e7a-b656-b5ec70493753" }""", HttpStatusCode.Created);

            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/v1/transcriptions")
            {
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                inspectCreateBody(body);
                return JsonResponse("""{ "id": "73d4357d-cad2-4338-a60d-ec6f2044f721", "status": "queued" }""", HttpStatusCode.Created);
            }

            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath == "/v1/transcriptions/73d4357d-cad2-4338-a60d-ec6f2044f721")
                return JsonResponse(JsonSerializer.Serialize(new { status, audio_duration_ms = 1000 }));

            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath == "/v1/transcriptions/73d4357d-cad2-4338-a60d-ec6f2044f721/transcript")
                return JsonResponse("""{ "text": "Hello", "tokens": [] }""");

            if (request.Method == HttpMethod.Delete)
            {
                DeletedPaths.Add(request.RequestUri!.AbsolutePath);
                DeletedHosts.Add(request.RequestUri.Host);
                return deleteResponder is null
                    ? NoContentResponse()
                    : await deleteResponder(cancellationToken);
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        }
    }

    private sealed class CapturingHandler(
        Func<HttpRequestMessage, byte[]?, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            return responder(request, body);
        }
    }

    private sealed class AsyncCapturingHandler(
        Func<HttpRequestMessage, byte[]?, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            return await responder(request, body, cancellationToken);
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
        public List<(PluginLogLevel Level, string Message)> Logs { get; } = [];
        public int SetSettingCount { get; private set; }
        public int NotifyCapabilitiesChangedCount { get; private set; }
        public Exception? StoreSecretException { get; init; }
        public Exception? DeleteSecretException { get; set; }
        public Exception? SetSettingException { get; set; }

        public Task StoreSecretAsync(string key, string value)
        {
            if (StoreSecretException is not null)
                throw StoreSecretException;

            Secrets[key] = value;
            return Task.CompletedTask;
        }

        public Task<string?> LoadSecretAsync(string key) =>
            Task.FromResult(Secrets.GetValueOrDefault(key));

        public Task DeleteSecretAsync(string key)
        {
            if (DeleteSecretException is not null)
                throw DeleteSecretException;

            Secrets.Remove(key);
            return Task.CompletedTask;
        }

        public T? GetSetting<T>(string key) =>
            _settings.TryGetValue(key, out var value)
                ? value.Deserialize<T>(s_jsonOptions)
                : default;

        public void SetSetting<T>(string key, T value)
        {
            if (SetSettingException is not null)
                throw SetSettingException;

            SetSettingCount++;
            _settings[key] = JsonSerializer.SerializeToElement(value, s_jsonOptions);
        }

        public string PluginDataDirectory => Path.GetTempPath();
        public string? ActiveAppProcessName => null;
        public string? ActiveAppName => null;
        public IPluginEventBus EventBus { get; } = new TestPluginEventBus();
        public IReadOnlyList<string> AvailableProfileNames => [];
        public void Log(PluginLogLevel level, string message) => Logs.Add((level, message));
        public void NotifyCapabilitiesChanged() => NotifyCapabilitiesChangedCount++;
        public IPluginLocalization Localization { get; } = new TestPluginLocalization();
    }

    private sealed class TestPluginLocalization : IPluginLocalization
    {
        public string CurrentLanguage => "en";
        public IReadOnlyList<string> AvailableLanguages => ["en"];
        public string GetString(string key) => key;
        public string GetString(string key, params object[] args) => string.Format(key, args);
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
