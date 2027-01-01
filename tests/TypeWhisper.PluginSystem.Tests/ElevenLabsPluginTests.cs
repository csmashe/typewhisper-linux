using System.Net;
using System.Text;
using System.Text.Json;
using TypeWhisper.Plugin.ElevenLabs;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

// The CapturingHandler lambdas assert on the outgoing request (method, URI,
// headers, body) and return a canned response. ReSharper reads xUnit asserts
// as precondition checks and concludes those parameters are only validated,
// never used — but asserting on the request is exactly what these tests
// verify, so the inspection is a false positive here.
// ReSharper disable ParameterOnlyUsedForPreconditionCheck.Local

namespace TypeWhisper.PluginSystem.Tests;

public class ElevenLabsPluginTests
{
    [Fact]
    public Task RequestFailures_AreClassified() =>
        ProviderFailureAssertions.VerifyAsync<ElevenLabsPlugin>();


    private static readonly JsonSerializerOptions s_manifestJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    [Fact]
    public void PluginVersion_MatchesManifestVersion()
    {
        var manifestPath = Path.GetFullPath(
            Path.Join(
                AppContext.BaseDirectory,
                "..",
                "..",
                "..",
                "..",
                "..",
                "plugins",
                "TypeWhisper.Plugin.ElevenLabs",
                "manifest.json"
            )
        );
        var manifest = JsonSerializer.Deserialize<PluginManifest>(
            File.ReadAllText(manifestPath),
            s_manifestJsonOptions
        );

        var sut = new ElevenLabsPlugin();

        Assert.NotNull(manifest);
        Assert.Equal(manifest.Version, sut.PluginVersion);
    }

    [Fact]
    public async Task ActivateAsync_UsesScribeV3AsDefaultModel()
    {
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "eleven-key" } };

        var sut = new ElevenLabsPlugin();
        await sut.ActivateAsync(host);

        Assert.Equal("com.typewhisper.elevenlabs", sut.PluginId);
        Assert.Equal("elevenlabs", sut.ProviderId);
        Assert.Equal(ElevenLabsPlugin.ScribeV3ModelId, sut.SelectedModelId);
        Assert.Equal(
            [ElevenLabsPlugin.ScribeV3ModelId, ElevenLabsPlugin.ScribeV2ModelId, ElevenLabsPlugin.MedicalModelId],
            sut.TranscriptionModels.Select(m => m.Id).ToArray()
        );
        Assert.Equal(
            [ElevenLabsPlugin.ScribeV3ModelId],
            sut.TranscriptionModels.Where(m => m.IsRecommended).Select(m => m.Id).ToArray()
        );
        Assert.True(sut.IsConfigured);
        Assert.True(sut.SupportsStreaming);
        Assert.False(sut.SupportsTranslation);
        Assert.Contains("de", sut.SupportedLanguages);
    }

    [Fact]
    public async Task SetSettingValueAsync_UpdatesApiKeyAndModel()
    {
        var host = new TestPluginHostServices();
        var sut = new ElevenLabsPlugin();
        await sut.ActivateAsync(host);

        await sut.SetSettingValueAsync("api-key", " eleven-key ");
        await sut.SetSettingValueAsync("selectedModel", ElevenLabsPlugin.DefaultModelId);

        Assert.Equal("eleven-key", host.Secrets["api-key"]);
        Assert.Equal(ElevenLabsPlugin.DefaultModelId, host.GetSetting<string>("selectedModel"));
        Assert.Equal(1, host.NotifyCapabilitiesChangedCount);
    }

    [Fact]
    public async Task ValidateApiKeyAsync_UsesUserEndpointAndXiApiKeyHeader()
    {
        var handler = new CapturingHandler((request, _) =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("https://api.elevenlabs.io/v1/user", request.RequestUri?.ToString());
                Assert.True(request.Headers.TryGetValues("xi-api-key", out var values));
                Assert.Equal("eleven-key", Assert.Single(values));
                return JsonResponse("""{"user_id":"u"}""");
            }
        );

        using var httpClient = new HttpClient(handler);
        var sut = new ElevenLabsPlugin(httpClient);

        Assert.Equal(ApiKeyCheck.Valid, await sut.ValidateApiKeyAsync("eleven-key"));
    }

    [Fact]
    public void DictionaryTermsBudget_MatchesProviderKeytermLimits()
    {
        using var sut = new ElevenLabsPlugin();

        Assert.Equal(1000, sut.DictionaryTermsBudget.MaxTerms);
        Assert.Equal(49, sut.DictionaryTermsBudget.MaxCharsPerTerm);
        Assert.Equal(5, sut.DictionaryTermsBudget.MaxWordsPerTerm);
    }

    [Theory]
    [InlineData("automatic", false, 1, true)]
    [InlineData("automatic", true, 1, false)]
    [InlineData("automatic", false, 0, false)]
    [InlineData("automatic", false, 2, false)]
    [InlineData("restOnly", false, 1, false)]
    public async Task SupportsStreaming_RequiresAutomaticModeWithoutBatchOnlyOptions(
        string mode, bool tagAudioEvents, int speakerCount, bool expected)
    {
        using var sut = new ElevenLabsPlugin();
        await sut.ActivateAsync(new TestPluginHostServices());

        await sut.SetSettingValueAsync("transcriptionMode", mode);
        await sut.SetSettingValueAsync("tagAudioEvents", tagAudioEvents ? "true" : "false");
        await sut.SetSettingValueAsync("numSpeakers", speakerCount.ToString(System.Globalization.CultureInfo.InvariantCulture));

        Assert.Equal(expected, sut.SupportsStreaming);
    }

    // Realtime ignores the prompt, so keyterms the REST request would send make the stream a preview.
    [Theory]
    [InlineData("automatic", true, true, false, true)]
    [InlineData("automatic", true, false, true, false)]
    [InlineData("automatic", false, true, true, false)]
    [InlineData("restOnly", true, true, false, false)]
    public async Task StreamingForPrompt_PreviewsWhenTheRestRequestWouldSendKeyterms(
        string mode, bool useDictionaryTerms, bool withTerms, bool streams, bool previews)
    {
        using var sut = new ElevenLabsPlugin();
        await sut.ActivateAsync(new TestPluginHostServices());
        await sut.SetSettingValueAsync("transcriptionMode", mode);
        await sut.SetSettingValueAsync("useDictionaryTerms", useDictionaryTerms ? "true" : "false");
        var prompt = withTerms ? PluginTranscriptionPrompt.Encode(null, ["Kubernetes"]) : null;

        Assert.Equal(streams, sut.SupportsStreamingForPrompt(prompt));
        Assert.Equal(previews, sut.SupportsStreamingPreviewForPrompt(prompt));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized,
        """{"detail":{"status":"missing_permissions","message":"The API key you used is missing the permission user_read to execute this operation."}}""",
        true, "Settings.ApiKeyUnverified")]
    [InlineData(HttpStatusCode.Unauthorized,
        """{"detail":{"status":"missing_permissions","message":"Missing speech_to_text permission"}}""",
        false, "Settings.ApiKeyInvalid")]
    [InlineData(HttpStatusCode.Unauthorized, """{"detail":{"status":"invalid_api_key"}}""", false, "Settings.ApiKeyInvalid")]
    [InlineData(HttpStatusCode.OK, """{"user_id":"u"}""", true, "Settings.ApiKeyValid")]
    [InlineData(HttpStatusCode.NoContent, "", true, "Settings.ApiKeyValid")]
    [InlineData(HttpStatusCode.Unauthorized, "not JSON", false, "Settings.ApiKeyInvalid")]
    [InlineData(HttpStatusCode.Forbidden,
        """{"detail":{"status":"missing_permissions","message":"The API key you used is missing the permission user_read to execute this operation."}}""",
        false, "Settings.ApiKeyInvalid")]
    [InlineData(HttpStatusCode.InternalServerError,
        """{"detail":{"status":"missing_permissions","message":"The API key you used is missing the permission user_read to execute this operation."}}""",
        false, "Settings.ApiKeyUnavailable")]
    [InlineData(HttpStatusCode.TooManyRequests, """{"detail":"rate limited"}""", false, "Settings.ApiKeyUnavailable")]
    public async Task ValidateAsync_ReportsUnverifiedForUserReadRestrictedKey(
        HttpStatusCode statusCode, string body, bool expectedSuccess, string expectedMessage)
    {
        using var httpClient = new HttpClient(new CapturingHandler((_, _) =>
        {
            var response = JsonResponse(body);
            response.StatusCode = statusCode;
            return response;
        }));
        using var sut = new ElevenLabsPlugin(httpClient);
        await sut.ActivateAsync(new TestPluginHostServices { Secrets = { ["api-key"] = "eleven-key" } });

        var result = await sut.ValidateAsync();

        Assert.NotNull(result);
        Assert.Equal(expectedSuccess, result.IsSuccess);
        Assert.Equal(expectedMessage, result.Message);
    }

    [Theory]
    [InlineData(typeof(HttpRequestException))]
    [InlineData(typeof(TaskCanceledException))]
    [InlineData(typeof(IOException))]
    public async Task ValidateApiKeyAsync_ReturnsUnavailableOnTransportFailure(Type exceptionType)
    {
        using var httpClient = new HttpClient(new CapturingHandler((_, _) =>
            throw (Exception)Activator.CreateInstance(exceptionType, "Request failed")!));
        using var sut = new ElevenLabsPlugin(httpClient);

        Assert.Equal(ApiKeyCheck.Unavailable, await sut.ValidateApiKeyAsync("eleven-key"));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, ApiKeyCheck.Unavailable)]
    [InlineData(HttpStatusCode.ServiceUnavailable, ApiKeyCheck.Unavailable)]
    [InlineData(HttpStatusCode.Unauthorized, ApiKeyCheck.Invalid)]
    [InlineData(HttpStatusCode.Forbidden, ApiKeyCheck.Unavailable)]
    [InlineData(HttpStatusCode.NotFound, ApiKeyCheck.Unavailable)]
    internal async Task ValidateApiKeyAsync_MapsStatusCodes(HttpStatusCode statusCode, ApiKeyCheck expected)
    {
        using var httpClient = new HttpClient(new CapturingHandler((_, _) =>
        {
            var response = JsonResponse("""{"detail":"no"}""");
            response.StatusCode = statusCode;
            return response;
        }));
        using var sut = new ElevenLabsPlugin(httpClient);

        Assert.Equal(expected, await sut.ValidateApiKeyAsync("eleven-key"));
    }

    [Fact]
    public async Task ValidateApiKeyAsync_PropagatesCallerCancellation()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        using var httpClient = new HttpClient(new CapturingHandler((_, _) => throw new TaskCanceledException("cancelled")));
        using var sut = new ElevenLabsPlugin(httpClient);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sut.ValidateApiKeyAsync("eleven-key", cts.Token));
    }

    [Theory]
    [InlineData("""{"detail":{"status":"missing_permissions","message":"The API key you used is missing the permission user_read to execute this operation."}}""", true)]
    [InlineData("""{"detail":{"status":"missing_permissions","message":"  THE API KEY YOU USED IS MISSING THE PERMISSION USER_READ TO EXECUTE THIS OPERATION.  "}}""", true)]
    [InlineData("""{"detail":{"status":"missing_permissions","message":"Missing speech_to_text permission"}}""", false)]
    [InlineData("""{"detail":{"status":"invalid_api_key","message":"The API key you used is missing the permission user_read to execute this operation."}}""", false)]
    [InlineData("not JSON", false)]
    [InlineData("[]", false)]
    [InlineData("""{"detail":null}""", false)]
    [InlineData("""{"detail":{}}""", false)]
    [InlineData("""{"detail":{"status":401}}""", false)]
    [InlineData("""{"detail":{"status":"missing_permissions","message":null}}""", false)]
    public void IsUserReadPermissionOnly_RecognizesOnlyUserReadRestriction(string json, bool expected)
    {
        Assert.Equal(expected, ElevenLabsPlugin.IsUserReadPermissionOnly(json));
    }

    [Fact]
    public async Task TranscribeAsync_SendsMultipartRequestAndParsesResponse()
    {
        var handler = new CapturingHandler((request, body) =>
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal(
                    "https://api.elevenlabs.io/v1/speech-to-text",
                    request.RequestUri?.ToString()
                );
                Assert.True(request.Headers.TryGetValues("xi-api-key", out var values));
                Assert.Equal("eleven-key", Assert.Single(values));
                Assert.StartsWith(
                    "multipart/form-data",
                    request.Content?.Headers.ContentType?.MediaType
                );

                Assert.NotNull(body);
                Assert.Contains("model_id", body);
                AssertMultipartPart(body, "model_id", "scribe_v3");
                Assert.Contains("language_code", body);
                Assert.Contains("de", body);
                Assert.Contains("keyterms", body);
                AssertMultipartPart(body, "timestamps_granularity", "word");
                Assert.Contains("TypeWhisper", body);
                Assert.Contains("ElevenLabs", body);
                Assert.DoesNotContain("bad<term", body);

                return JsonResponse(
                    """
                    {
                      "language_code": "deu",
                      "text": "Hallo Welt",
                      "words": [
                        { "text": "Hallo", "start": 0.1, "end": 0.5, "type": "word" },
                        { "text": " ", "start": 0.5, "end": 0.6, "type": "spacing" },
                        { "text": "Welt", "start": 0.6, "end": 1.0, "type": "word" }
                      ]
                    }
                    """
                );
            }
        );

        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "eleven-key" } };

        using var httpClient = new HttpClient(handler);
        var sut = new ElevenLabsPlugin(httpClient);
        await sut.ActivateAsync(host);

        var result = await sut.TranscribeAsync(
            [1, 2, 3],
            "de",
            false,
            "TypeWhisper, TypeWhisper, bad<term, ElevenLabs",
            CancellationToken.None
        );

        Assert.Equal("Hallo Welt", result.Text);
        Assert.Equal("de", result.DetectedLanguage);
        Assert.Equal(1.0, result.DurationSeconds);
        var segment = Assert.Single(result.Segments);
        Assert.Equal(("Hallo Welt", 0.1, 1.0), (segment.Text, segment.Start, segment.End));
    }

    [Fact]
    public void ParseRestResponse_GroupsWordsIntoSentencesAndPauses()
    {
        var result = ElevenLabsPlugin.ParseRestResponse(
            """
            {
              "text": "Yes. I think so. Then a pause [laughs] and more",
              "words": [
                { "text": "Yes.", "start": 0.0, "end": 0.3, "type": "word" },
                { "text": " ", "type": "spacing" },
                { "text": "I", "start": 0.4, "end": 0.5, "type": "word" },
                { "text": " ", "type": "spacing" },
                { "text": "think", "start": 0.5, "end": 0.8, "type": "word" },
                { "text": " ", "type": "spacing" },
                { "text": "so.\"", "start": 0.8, "end": 1.0, "type": "word" },
                { "text": " ", "type": "spacing" },
                { "text": "Then", "start": 1.1, "end": 1.3, "type": "word" },
                { "text": " ", "type": "spacing" },
                { "text": "a", "start": 1.3, "end": 1.4, "type": "word" },
                { "text": " ", "type": "spacing" },
                { "text": "pause", "start": 1.4, "end": 1.8, "type": "word" },
                { "text": " ", "type": "spacing" },
                { "text": "[laughs]", "start": 3.0, "end": 3.5, "type": "audio_event" },
                { "text": " ", "type": "spacing" },
                { "text": "and", "start": 3.6, "end": 3.8, "type": "word" },
                { "text": " ", "type": "spacing" },
                { "text": "bad", "start": "x", "end": 4.0, "type": "word" },
                { "text": "more", "start": 3.9, "end": 4.2, "type": "word" },
                { "text": "noise", "start": 4.2, "end": 4.3, "type": "unknown" }
              ]
            }
            """,
            fallbackLanguage: null
        );

        Assert.Equal(
            [("Yes. I think so.\"", 0.0, 1.0), ("Then a pause", 1.1, 1.8), ("[laughs] and more", 3.0, 4.2)],
            result.Segments.Select(s => (s.Text, s.Start, s.End)).ToArray()
        );
        Assert.Equal(4.2, result.DurationSeconds);
    }

    [Fact]
    public void ParseRestResponse_SplitsSegmentsWithoutSentenceEndAfterThirtySeconds()
    {
        var words = Enumerable.Range(0, 40)
            .Select(i => $$"""{ "text": "w{{i}}", "start": {{i}}, "end": {{i}}.9, "type": "word" }""");
        var result = ElevenLabsPlugin.ParseRestResponse(
            $$"""{ "text": "", "words": [{{string.Join(",", words)}}] }""", fallbackLanguage: null);

        Assert.Equal([(0.0, 29.9), (30.0, 39.9)], result.Segments.Select(s => (s.Start, s.End)).ToArray());
    }

    [Fact]
    public void ParseRestResponse_ClosesSegmentBeforeAWordWouldRunItPastThirtySeconds()
    {
        (double Start, double End)[] times =
            [.. Enumerable.Range(0, 29).Select(i => ((double)i, i + 1.0)), (29, 31), (31, 66), (66, 67)];
        var words = times.Select((t, i) => $$"""{ "text": "w{{i}}", "start": {{t.Start}}, "end": {{t.End}}, "type": "word" }""");
        var result = ElevenLabsPlugin.ParseRestResponse(
            $$"""{ "text": "", "words": [{{string.Join(",", words)}}] }""", fallbackLanguage: null);

        Assert.Equal(
            [(0.0, 29.0), (29.0, 31.0), (31.0, 66.0), (66.0, 67.0)],
            result.Segments.Select(s => (s.Start, s.End)).ToArray());
    }

    [Fact]
    public void ParseRestResponse_KeepsAnOversizedWordInItsOwnSegment()
    {
        var result = ElevenLabsPlugin.ParseRestResponse(
            """
            {
              "text": "long short",
              "words": [
                { "text": "long", "start": 0, "end": 35, "type": "word" },
                { "text": " ", "type": "spacing" },
                { "text": "short", "start": 1, "end": 2, "type": "word" }
              ]
            }
            """,
            fallbackLanguage: null
        );

        Assert.Equal(
            [("long", 0.0, 35.0), ("short", 1.0, 2.0)],
            result.Segments.Select(s => (s.Text, s.Start, s.End)).ToArray()
        );
    }

    [Fact]
    public async Task MedicalModel_IsBatchOnlyAndNotifiesWhenStreamingChanges()
    {
        var bodies = new List<string>();
        using var httpClient = new HttpClient(new CapturingHandler((_, body) =>
        {
            bodies.Add(body!);
            return JsonResponse("""{"text":"Hello"}""");
        }));
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "eleven-key" } };
        using var sut = new ElevenLabsPlugin(httpClient);
        await sut.ActivateAsync(host);
        Assert.True(sut.SupportsStreaming);

        await sut.SetSettingValueAsync("selectedModel", ElevenLabsPlugin.MedicalModelId);

        Assert.False(sut.SupportsStreaming);
        Assert.Equal(1, host.NotifyCapabilitiesChangedCount);
        Assert.Equal(ElevenLabsPlugin.MedicalModelId, host.GetSetting<string>("selectedModel"));
        var ex = await Assert.ThrowsAsync<PluginRequestException>(() => sut.StartStreamingAsync(null, CancellationToken.None));
        Assert.Equal(PluginRequestFailureKind.Configuration, ex.FailureKind);

        await sut.TranscribeAsync([1, 2, 3], null, false, null, CancellationToken.None);
        AssertMultipartPart(Assert.Single(bodies), "model_id", "scribe_v2_medical");

        await sut.SetSettingValueAsync("selectedModel", ElevenLabsPlugin.MedicalModelId);
        Assert.Equal(1, host.NotifyCapabilitiesChangedCount);
        await sut.SetSettingValueAsync("selectedModel", ElevenLabsPlugin.DefaultModelId);
        Assert.True(sut.SupportsStreaming);
        Assert.Equal(2, host.NotifyCapabilitiesChangedCount);
    }

    [Fact]
    public async Task ActivateAsync_SavesARetiredModelAsScribeV3()
    {
        var host = new TestPluginHostServices();
        host.SetSetting("selectedModel", "scribe_v1");
        using var sut = new ElevenLabsPlugin();

        await sut.ActivateAsync(host);

        Assert.Equal(ElevenLabsPlugin.ScribeV3ModelId, sut.SelectedModelId);
        Assert.Equal(ElevenLabsPlugin.ScribeV3ModelId, host.GetSetting<string>("selectedModel"));
    }

    [Fact]
    public async Task ActivateAsync_KeepsASavedScribeV2Selection()
    {
        var bodies = new List<string>();
        using var httpClient = new HttpClient(new CapturingHandler((_, body) =>
        {
            bodies.Add(body!);
            return JsonResponse("""{"text":"Hello"}""");
        }));
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "eleven-key" } };
        host.SetSetting("selectedModel", "scribe_v2");
        using var sut = new ElevenLabsPlugin(httpClient);

        await sut.ActivateAsync(host);

        Assert.Equal(ElevenLabsPlugin.ScribeV2ModelId, sut.SelectedModelId);
        Assert.Equal("scribe_v2", host.GetSetting<string>("selectedModel"));
        Assert.True(sut.SupportsStreaming);
        await sut.TranscribeAsync([1, 2, 3], null, false, null, CancellationToken.None);
        AssertMultipartPart(Assert.Single(bodies), "model_id", "scribe_v2");
    }

    [Theory]
    [InlineData("scribe_v3", "scribe_v3_live")]
    [InlineData("scribe_v2", "scribe_v2_realtime")]
    [InlineData("scribe_v2_medical", null)]
    [InlineData("scribe_v1", null)]
    public void RealtimeModelIdFor_MapsEachModelToItsLiveVariant(string modelId, string? expected)
    {
        Assert.Equal(expected, ElevenLabsPlugin.RealtimeModelIdFor(modelId));
        Assert.Equal(modelId == "scribe_v3", ElevenLabsPlugin.SupportsMultilangMode(modelId));
    }

    [Theory]
    [InlineData("scribe_v3", true, "scribe_v3_live", true)]
    [InlineData("scribe_v3", false, "scribe_v3_live", false)]
    [InlineData("scribe_v2", true, "scribe_v2_realtime", false)]
    public async Task CreateStreamingAdapter_SendsMultilangModeOnlyToScribeV3Live(
        string modelId, bool multilangMode, string expectedRealtimeModel, bool expectMultilang)
    {
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "eleven-key" } };
        using var sut = new ElevenLabsPlugin();
        await sut.ActivateAsync(host);
        await sut.SetSettingValueAsync("multilangMode", multilangMode ? "true" : "false");
        await sut.SetSettingValueAsync("selectedModel", modelId);

        var options = await sut.CreateStreamingAdapter("de").GetConnectionOptionsAsync(CancellationToken.None);
        var uri = options.Uri.AbsoluteUri;

        Assert.Contains($"model_id={expectedRealtimeModel}", uri);
        Assert.Contains("language_code=de", uri);
        Assert.Equal(expectMultilang, uri.Contains("multilang_mode=true", StringComparison.Ordinal));
        Assert.DoesNotContain("multilang_mode=false", uri);
    }

    [Fact]
    public async Task MultilangMode_DefaultsOffPersistsAndShowsOnlyForScribeV3()
    {
        var host = new TestPluginHostServices();
        using var sut = new ElevenLabsPlugin();
        await sut.ActivateAsync(host);

        Assert.False(sut.MultilangMode);
        Assert.Equal("false", await sut.GetSettingValueAsync("multilangMode"));
        Assert.Contains(sut.GetSettingDefinitions(), d => d.Key == "multilangMode");

        await sut.SetSettingValueAsync("multilangMode", "true");
        Assert.True(host.GetSetting<bool>("multilangMode"));
        Assert.Equal(0, host.NotifyCapabilitiesChangedCount);

        // Both models stream, so only the field list changes; the notification reloads the settings page.
        await sut.SetSettingValueAsync("selectedModel", ElevenLabsPlugin.ScribeV2ModelId);
        Assert.Equal(1, host.NotifyCapabilitiesChangedCount);
        Assert.DoesNotContain(sut.GetSettingDefinitions(), d => d.Key == "multilangMode");
        Assert.Equal("true", await sut.GetSettingValueAsync("multilangMode"));

        await sut.SetSettingValueAsync("selectedModel", ElevenLabsPlugin.MedicalModelId);
        Assert.Equal(2, host.NotifyCapabilitiesChangedCount);
        await sut.SetSettingValueAsync("selectedModel", ElevenLabsPlugin.ScribeV3ModelId);
        Assert.Equal(3, host.NotifyCapabilitiesChangedCount);
        Assert.Contains(sut.GetSettingDefinitions(), d => d.Key == "multilangMode");

        using var reloaded = new ElevenLabsPlugin();
        await reloaded.ActivateAsync(host);
        Assert.True(reloaded.MultilangMode);
    }

    [Fact]
    public void SupportedLanguages_DropCodesTheApiRejects()
    {
        using var sut = new ElevenLabsPlugin();

        Assert.DoesNotContain("haw", sut.SupportedLanguages);
        Assert.DoesNotContain("jw", sut.SupportedLanguages);
        Assert.DoesNotContain("vo", sut.SupportedLanguages);
        Assert.DoesNotContain("ln", sut.SupportedLanguages);
        foreach (var code in new[] { "jv", "ast", "ga", "nso", "zu" })
            Assert.Contains(code, sut.SupportedLanguages);
        Assert.Equal(sut.SupportedLanguages.Order(StringComparer.Ordinal), sut.SupportedLanguages);
        Assert.Equal(sut.SupportedLanguages.Count, sut.SupportedLanguages.Distinct().Count());
    }

    [Theory]
    // Bodies as ElevenLabs sends them (request_id dropped).
    [InlineData("""{"detail":{"type":"invalid_request","code":"quota_exceeded","message":"This request exceeds your API key (qa) quota of 1. You have 1 credits remaining, while 17 credits are required for this request.","status":"quota_exceeded"}}""", PluginRequestFailureKind.Permission, "Errors.QuotaExceeded")]
    [InlineData("""{"detail":{"type":"authentication_error","code":"unauthorized","message":"The API key you used is missing the permission speech_to_text to execute this operation.","status":"missing_permissions"}}""", PluginRequestFailureKind.Permission, "Errors.MissingSpeechToTextPermission")]
    [InlineData("""{"detail":{"type":"authentication_error","code":"unauthorized","message":"Invalid API key","status":"invalid_api_key"}}""", PluginRequestFailureKind.Authentication, "Errors.ApiKeyRejected")]
    [InlineData("not JSON provider text", PluginRequestFailureKind.Authentication, "Errors.ApiKeyRejected")]
    public async Task TranscribeAsync_NamesTheCauseOfAnUnauthorizedResponse(
        string body, PluginRequestFailureKind expectedKind, string expectedMessage)
    {
        using var httpClient = new HttpClient(new CapturingHandler((_, _) =>
        {
            var response = JsonResponse(body);
            response.StatusCode = HttpStatusCode.Unauthorized;
            return response;
        }));
        using var sut = new ElevenLabsPlugin(httpClient);
        await sut.ActivateAsync(new TestPluginHostServices { Secrets = { ["api-key"] = "eleven-key" } });

        var ex = await Assert.ThrowsAsync<PluginRequestException>(
            () => sut.TranscribeAsync([1, 2, 3], null, false, null, CancellationToken.None));

        Assert.Equal(expectedKind, ex.FailureKind);
        Assert.Equal(401, ex.HttpStatusCode);
        Assert.Equal(expectedMessage, ex.Message);
    }

    [Fact]
    public void ExtractKeyterms_FiltersUnsupportedTerms()
    {
        var terms = ElevenLabsPlugin.ExtractKeyterms(
            "TypeWhisper, TypeWhisper, too many words in this single keyterm, bad<term, ElevenLabs"
        );

        Assert.Equal(["TypeWhisper", "ElevenLabs"], terms);
    }

    [Theory]
    [InlineData(true, new[] { "Acme", "Beta", "Washington, D.C.", "type script" })]
    [InlineData(false, new[] { "Acme", "Beta" })]
    public async Task TranscribeAsync_SendsDictionaryTermsWholeOnlyWhenEnabled(bool enabled, string[] expected)
    {
        string? capturedBody = null;
        using var httpClient = new HttpClient(new CapturingHandler((_, body) =>
        {
            capturedBody = body;
            return JsonResponse("""{"text":"ok"}""");
        }));
        using var sut = new ElevenLabsPlugin(httpClient);
        await sut.ActivateAsync(new TestPluginHostServices { Secrets = { ["api-key"] = "eleven-key" } });
        await sut.SetSettingValueAsync("useDictionaryTerms", enabled ? "true" : "false");

        var prompt = PluginTranscriptionPrompt.Encode(
            "Acme, Beta\nacme",
            ["Washington, D.C.", "BETA", "bad<term", "one two three four five six", "type script"]);
        await sut.TranscribeAsync([1, 2, 3], null, false, prompt, CancellationToken.None);

        Assert.NotNull(capturedBody);
        Assert.Equal(expected.Length, CountMultipartParts(capturedBody, "keyterms"));
        foreach (var term in expected)
            AssertMultipartPart(capturedBody, "keyterms", term);
        Assert.DoesNotContain(PluginTranscriptionPrompt.EnvelopePrefix.TrimEnd(), capturedBody);
    }

    [Fact]
    public async Task UseDictionaryTerms_DefaultsOffAndControlsStructuredTerms()
    {
        var host = new TestPluginHostServices();
        using var sut = new ElevenLabsPlugin();
        await sut.ActivateAsync(host);

        Assert.False(sut.SupportsStructuredDictionaryTerms);
        Assert.Equal("false", await sut.GetSettingValueAsync("useDictionaryTerms"));

        await sut.SetSettingValueAsync("useDictionaryTerms", "true");

        Assert.True(sut.SupportsStructuredDictionaryTerms);
        Assert.True(host.GetSetting<bool>("useDictionaryTerms"));
        Assert.Equal(0, host.NotifyCapabilitiesChangedCount);

        using var reloaded = new ElevenLabsPlugin();
        await reloaded.ActivateAsync(host);
        Assert.True(reloaded.SupportsStructuredDictionaryTerms);
    }

    [Fact]
    public void ExtractKeyterms_RejectsMalformedEnvelope()
    {
        Assert.Throws<FormatException>(() =>
            ElevenLabsPlugin.ExtractKeyterms(PluginTranscriptionPrompt.EnvelopePrefix + "{\"text\":\"x\"}"));
    }

    [Fact]
    public void BuildRealtimeUri_UsesScribeRealtimeAndManualCommits()
    {
        var uri = ElevenLabsStreamingSession
            .BuildRealtimeUri("scribe_v2_realtime", "de", noVerbatim: true)
            .AbsoluteUri;

        Assert.StartsWith("wss://api.elevenlabs.io/v1/speech-to-text/realtime?", uri);
        Assert.Contains("model_id=scribe_v2_realtime", uri);
        Assert.Contains("audio_format=pcm_16000", uri);
        Assert.Contains("commit_strategy=manual", uri);
        Assert.DoesNotContain("vad", uri);
        Assert.Contains("include_timestamps=true", uri);
        Assert.Contains("include_language_detection=true", uri);
        Assert.Contains("no_verbatim=true", uri);
        Assert.Contains("language_code=de", uri);
    }

    [Fact]
    public void BuildAudioChunkPayload_EncodesAudioAndCommitFlag()
    {
        var json = ElevenLabsStreamingSession.BuildAudioChunkPayload([1, 2, 3], true);

        using var doc = JsonDocument.Parse(json);
        Assert.Equal("input_audio_chunk", doc.RootElement.GetProperty("message_type").GetString());
        Assert.Equal(
            Convert.ToBase64String([1, 2, 3]),
            doc.RootElement.GetProperty("audio_base_64").GetString()
        );
        Assert.Equal(16000, doc.RootElement.GetProperty("sample_rate").GetInt32());
        Assert.True(doc.RootElement.GetProperty("commit").GetBoolean());
    }

    [Theory]
    [InlineData("committed_transcript", "committed_transcript_with_timestamps", "deu", "de")]
    [InlineData("committed_transcript_with_timestamps", "committed_transcript", "deu", "de")]
    [InlineData("committed_transcript", "committed_transcript_with_timestamps", null, null)]
    public void CommittedVariants_WithChosenLanguage_SurfaceFirstMessageAtOnce(
        string firstType, string secondType, string? firstLanguage, string? expectedLanguage)
    {
        var adapter = new ElevenLabsWebSocketAdapter("key", "scribe_v2_realtime", "de", noVerbatim: true);
        var first = adapter.HandleMessage(System.Net.WebSockets.WebSocketMessageType.Text,
            JsonSerializer.SerializeToUtf8Bytes(new
            {
                message_type = firstType,
                text = "Hallo Welt",
                language_code = firstLanguage,
            }));
        var second = adapter.HandleMessage(System.Net.WebSockets.WebSocketMessageType.Text,
            JsonSerializer.SerializeToUtf8Bytes(new
            {
                message_type = secondType,
                text = "Hallo Welt",
                language_code = "eng",
            }));

        var final = Assert.Single(first.Transcripts);
        Assert.True(final.IsFinal);
        Assert.Equal(expectedLanguage, final.DetectedLanguage);
        Assert.Empty(second.Transcripts);
    }

    [Theory]
    [InlineData("deu", "de")]
    [InlineData("ENG", "en")]
    [InlineData("cmn", "zh")]
    [InlineData("de", "de")]
    [InlineData(" fr ", "fr")]
    [InlineData("xyz", "xyz")]
    [InlineData(" ", null)]
    [InlineData(null, null)]
    public void LanguageCodes_FoldKnownThreeLetterCodesAndKeepTheRest(string? code, string? expected)
    {
        Assert.Equal(expected, ElevenLabsLanguageCodes.Canonicalize(code));
    }

    [Theory]
    [InlineData("partial_transcript", false)]
    [InlineData("committed_transcript", true)]
    [InlineData("committed_transcript_with_timestamps", true)]
    public void TryParseTranscriptEvent_ReportsMessageLanguage(string messageType, bool isFinal)
    {
        foreach (var language in new[] { "deu", " deu ", " ", null })
        {
            var json = JsonSerializer.Serialize(new
            {
                message_type = messageType,
                text = "Hallo Welt",
                language_code = language,
            });
            Assert.True(ElevenLabsStreamingSession.TryParseTranscriptEvent(
                json, out var transcript, out var error));
            Assert.Null(error);
            Assert.NotNull(transcript);
            Assert.Equal("Hallo Welt", transcript.Text);
            Assert.Equal(isFinal, transcript.IsFinal);
            Assert.Equal(string.IsNullOrWhiteSpace(language) ? null : "de", transcript.DetectedLanguage);
        }

        Assert.True(ElevenLabsStreamingSession.TryParseTranscriptEvent(
            $$"""{"message_type":"{{messageType}}","text":"Hallo Welt"}""",
            out var withoutLanguage, out _));
        Assert.Null(withoutLanguage!.DetectedLanguage);
    }

    [Fact]
    public void TryParseTranscriptEvent_ParsesPartialCommittedAndErrorMessages()
    {
        var parsedPartial = ElevenLabsStreamingSession.TryParseTranscriptEvent(
            """{"message_type":"partial_transcript","text":"Hello"}""",
            out var partial,
            out var partialError
        );
        var parsedFinal = ElevenLabsStreamingSession.TryParseTranscriptEvent(
            """{"message_type":"committed_transcript_with_timestamps","text":"Hello world","language_code":"en"}""",
            out var final,
            out var finalError
        );
        var parsedError = ElevenLabsStreamingSession.TryParseTranscriptEvent(
            """{"message_type":"scribe_auth_error","message":"Invalid API key"}""",
            out var errorEvent,
            out var error
        );
        var parsedInvalidRequest = ElevenLabsStreamingSession.TryParseTranscriptEvent(
            """{"message_type":"invalid_request","error":"Unsupported language code"}""",
            out var invalidRequestEvent,
            out var invalidRequestError
        );

        Assert.True(parsedPartial);
        Assert.Equal(new StreamingTranscriptEvent("Hello", false), partial);
        Assert.Null(partialError);

        Assert.True(parsedFinal);
        Assert.Equal(new StreamingTranscriptEvent("Hello world", true) { DetectedLanguage = "en" }, final);
        Assert.Null(finalError);

        Assert.False(parsedError);
        Assert.Null(errorEvent);
        Assert.Equal("Invalid API key", error);

        Assert.False(parsedInvalidRequest);
        Assert.Null(invalidRequestEvent);
        Assert.Equal("Unsupported language code", invalidRequestError);
    }


    [Fact]
    public async Task TranscriptionSettings_PersistAndNotifyCapabilityChanges()
    {
        var host = new TestPluginHostServices();
        using var sut = new ElevenLabsPlugin();
        await sut.ActivateAsync(host);

        await sut.SetSettingValueAsync("transcriptionMode", "restOnly");
        await sut.SetSettingValueAsync("tagAudioEvents", "true");
        await sut.SetSettingValueAsync("noVerbatim", "false");
        await sut.SetSettingValueAsync("numSpeakers", "33");

        Assert.Equal("restOnly", host.GetSetting<string>("transcriptionMode"));
        Assert.True(host.GetSetting<bool>("tagAudioEvents"));
        Assert.False(host.GetSetting<bool>("noVerbatim"));
        Assert.Equal(32, host.GetSetting<int>("numSpeakers"));
        Assert.False(sut.SupportsStreaming);
        Assert.Equal(1, host.NotifyCapabilitiesChangedCount);
        await sut.SetSettingValueAsync("transcriptionMode", "restOnly");
        Assert.Equal(1, host.NotifyCapabilitiesChangedCount);

        using var reloaded = new ElevenLabsPlugin();
        await reloaded.ActivateAsync(host);
        Assert.Equal(ElevenLabsTranscriptionMode.RestOnly, reloaded.TranscriptionMode);
        Assert.True(reloaded.TagAudioEvents);
        Assert.False(reloaded.NoVerbatim);
        Assert.Equal(32, reloaded.SpeakerCount);

        await sut.SetSettingValueAsync("transcriptionMode", "unknown");
        await sut.SetSettingValueAsync("numSpeakers", "invalid");
        Assert.Equal("restOnly", await sut.GetSettingValueAsync("transcriptionMode"));
        Assert.Equal("32", await sut.GetSettingValueAsync("numSpeakers"));
        Assert.Equal(1, host.NotifyCapabilitiesChangedCount);
        await sut.SetSettingValueAsync("numSpeakers", "-1");
        Assert.Equal(0, host.GetSetting<int>("numSpeakers"));
        await sut.SetSettingValueAsync("transcriptionMode", "automatic");
        Assert.False(sut.SupportsStreaming);
        await sut.SetSettingValueAsync("tagAudioEvents", "false");
        await sut.SetSettingValueAsync("numSpeakers", "1");
        Assert.True(sut.SupportsStreaming);
        Assert.Equal(2, host.NotifyCapabilitiesChangedCount);
    }

    [Fact]
    public async Task GetSettingValueAsync_ReportsDefaultsExplicitly()
    {
        using var sut = new ElevenLabsPlugin();
        await sut.ActivateAsync(new TestPluginHostServices());

        Assert.Equal("automatic", await sut.GetSettingValueAsync("transcriptionMode"));
        Assert.Equal("true", await sut.GetSettingValueAsync("noVerbatim"));
        Assert.Equal("false", await sut.GetSettingValueAsync("tagAudioEvents"));
        Assert.Equal("1", await sut.GetSettingValueAsync("numSpeakers"));
    }

    [Fact]
    public async Task TranscribeAsync_AppliesCustomOptionsAndOmitsAutomaticSpeakerCount()
    {
        var bodies = new List<string>();
        using var httpClient = new HttpClient(new CapturingHandler((_, body) =>
        {
            Assert.NotNull(body);
            bodies.Add(body);
            return JsonResponse("""{"text":"Hello"}""");
        }));
        using var sut = new ElevenLabsPlugin(httpClient);
        await sut.ActivateAsync(new TestPluginHostServices { Secrets = { ["api-key"] = "eleven-key" } });
        await sut.SetSettingValueAsync("tagAudioEvents", "true");
        await sut.SetSettingValueAsync("noVerbatim", "false");
        await sut.SetSettingValueAsync("numSpeakers", "0");

        await sut.TranscribeAsync([1, 2, 3], null, false, null, CancellationToken.None);
        var automaticBody = Assert.Single(bodies);
        AssertMultipartPart(automaticBody, "tag_audio_events", "true");
        AssertMultipartPart(automaticBody, "no_verbatim", "false");
        Assert.DoesNotContain("num_speakers", automaticBody);

        await sut.SetSettingValueAsync("numSpeakers", "3");
        await sut.TranscribeAsync([1, 2, 3], null, false, null, CancellationToken.None);
        Assert.Equal(2, bodies.Count);
        AssertMultipartPart(bodies[1], "num_speakers", "3");
    }

    [Fact]
    public async Task TranscribeAsync_DefaultsCleanUpTranscriptAndSkipAudioEvents()
    {
        using var httpClient = new HttpClient(new CapturingHandler((_, body) =>
        {
            Assert.NotNull(body);
            AssertMultipartPart(body, "no_verbatim", "true");
            AssertMultipartPart(body, "tag_audio_events", "false");
            AssertMultipartPart(body, "num_speakers", "1");
            return JsonResponse("""{"text":"Hello"}""");
        }));
        using var sut = new ElevenLabsPlugin(httpClient);
        await sut.ActivateAsync(new TestPluginHostServices { Secrets = { ["api-key"] = "eleven-key" } });

        await sut.TranscribeAsync([1, 2, 3], null, false, null, CancellationToken.None);
    }

    [Fact]
    public void BuildRealtimeUri_CarriesNoVerbatimFalse()
    {
        var uri = ElevenLabsStreamingSession.BuildRealtimeUri("scribe_v2_realtime", null, noVerbatim: false);
        Assert.Contains("no_verbatim=false", uri.AbsoluteUri);
        Assert.DoesNotContain("language_code=", uri.AbsoluteUri);
        Assert.DoesNotContain("multilang_mode", uri.AbsoluteUri);
    }

    [Fact]
    public void ExtractKeyterms_SplitsOnNewlinesAndCountsAnyWhitespace()
    {
        Assert.Equal(
            ["Alpha", "Beta Gamma", "Delta", "Eps\tZeta"],
            ElevenLabsPlugin.ExtractKeyterms("Alpha\r\nBeta Gamma\nDelta,Eps\tZeta")
        );
        Assert.Empty(ElevenLabsPlugin.ExtractKeyterms("one two three four five six"));
        Assert.Empty(ElevenLabsPlugin.ExtractKeyterms("one\ttwo\tthree\tfour\tfive\tsix"));
    }

    [Fact]
    public void ExtractKeyterms_LimitsRequestToOneThousandTerms()
    {
        var terms = ElevenLabsPlugin.ExtractKeyterms(
            string.Join(",", Enumerable.Range(0, 1005).Select(i => $"term{i}"))
        );
        Assert.Equal(1000, terms.Count);
        Assert.Equal("term0", terms[0]);
        Assert.Equal("term999", terms[^1]);
    }

    [Fact]
    public void SettingsLocalization_AllLocalesExposeTheSameKeys()
    {
        var english = LoadLocalization("en");
        var keys = english.EnumerateObject().Select(p => p.Name).Order().ToArray();
        using var sut = new ElevenLabsPlugin();
        foreach (var definition in sut.GetSettingDefinitions())
        {
            Assert.Contains(definition.Label, keys);
            if (definition.Description is { } description)
                Assert.Contains(description, keys);
            foreach (var option in definition.Options ?? [])
                if (option.Label.StartsWith("Settings.", StringComparison.Ordinal))
                    Assert.Contains(option.Label, keys);
        }
        foreach (var locale in new[] { "de", "es", "ru" })
        {
            var localized = LoadLocalization(locale);
            Assert.Equal(keys, localized.EnumerateObject().Select(p => p.Name).Order().ToArray());
            Assert.NotEqual(
                english.GetProperty("Settings.TranscriptionMode").GetString(),
                localized.GetProperty("Settings.TranscriptionMode").GetString()
            );
        }
    }

    private static void AssertMultipartPart(string body, string name, string value) =>
        Assert.Contains($"Content-Disposition: form-data; name={name}\r\n\r\n{value}\r\n", body);

    private static int CountMultipartParts(string body, string name) =>
        body.Split($"Content-Disposition: form-data; name={name}\r\n").Length - 1;

    private static JsonElement LoadLocalization(string language)
    {
        var basePath = Path.GetFullPath(AppContext.BaseDirectory);
        var relativeLocalizationPath = Path.Join(
            "..", "..", "..", "..", "..",
            "plugins", "TypeWhisper.Plugin.ElevenLabs", "Localization", $"{language}.json");
        var localizationPath = Path.GetFullPath(relativeLocalizationPath, basePath);
        using var doc = JsonDocument.Parse(File.ReadAllText(localizationPath));
        return doc.RootElement.Clone();
    }

    private static HttpResponseMessage JsonResponse(string json)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
    }

    private sealed class CapturingHandler(
        Func<HttpRequestMessage, string?, HttpResponseMessage> responder
    ) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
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

        public Task<string?> LoadSecretAsync(string key)
        {
            return Task.FromResult(Secrets.GetValueOrDefault(key));
        }

        public Task DeleteSecretAsync(string key)
        {
            Secrets.Remove(key);
            return Task.CompletedTask;
        }

        public T? GetSetting<T>(string key)
        {
            return _settings.TryGetValue(key, out var value) ? value.Deserialize<T>(s_jsonOptions) : default;
        }

        public void SetSetting<T>(string key, T value)
        {
            _settings[key] = JsonSerializer.SerializeToElement(value, s_jsonOptions);
        }

        public string PluginDataDirectory => Path.GetTempPath();
        public string? ActiveAppProcessName => null;
        public string? ActiveAppName => null;
        public IPluginEventBus EventBus { get; } = new TestPluginEventBus();
        public IReadOnlyList<string> AvailableProfileNames => [];

        public void Log(PluginLogLevel level, string message) { }

        public void NotifyCapabilitiesChanged()
        {
            NotifyCapabilitiesChangedCount++;
        }

        public IPluginLocalization Localization { get; } = new TestPluginLocalization();
    }

    private sealed class TestPluginLocalization : IPluginLocalization
    {
        public string CurrentLanguage => "en";
        public IReadOnlyList<string> AvailableLanguages => ["en"];

        public string GetString(string key)
        {
            return key;
        }

        public string GetString(string key, params object[] args)
        {
            return string.Format(key, args);
        }
    }

    private sealed class TestPluginEventBus : IPluginEventBus
    {
        public void Publish<T>(T pluginEvent)
            where T : PluginEvent
        {
        }

        public IDisposable Subscribe<T>(Func<T, Task> handler)
            where T : PluginEvent
        {
            return new NoOpDisposable();
        }
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public void Dispose() { }
    }
}
