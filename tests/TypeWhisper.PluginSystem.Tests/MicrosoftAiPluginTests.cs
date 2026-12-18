using System.Runtime.CompilerServices;
using TypeWhisper.Linux.Services.Plugins;
using System.Net;
using System.Text;
using System.Text.Json;
using TypeWhisper.Plugin.MicrosoftAi;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class MicrosoftAiPluginTests
{
    [Fact]
    public void ManifestAndPlugin_ExposeMicrosoftAiMetadataAndFallbackModels()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Join(PluginDirectory(), "manifest.json")));
        using var sut = new MicrosoftAiPlugin();

        Assert.Equal("com.typewhisper.microsoft-ai", sut.PluginId);
        Assert.Equal("microsoft-ai", sut.ProviderId);
        Assert.Equal("Microsoft AI (MAI Transcribe)", sut.ProviderDisplayName);
        Assert.Equal(sut.PluginId, manifest.RootElement.GetProperty("id").GetString());
        Assert.Equal(sut.PluginVersion, manifest.RootElement.GetProperty("version").GetString());
        Assert.Equal("transcription", manifest.RootElement.GetProperty("categories")[0].GetString());
        Assert.True(manifest.RootElement.GetProperty("requiresApiKey").GetBoolean());
        Assert.Equal(
            ["MAI-Transcribe-2.5", "MAI-Transcribe-2"],
            sut.TranscriptionModels.Select(model => model.Id).ToArray());
        Assert.Equal(["MAI Transcribe 2.5", "MAI Transcribe 2"],
            sut.TranscriptionModels.Select(model => model.DisplayName).ToArray());
        Assert.Equal([true, false], sut.TranscriptionModels.Select(model => model.IsRecommended).ToArray());
        Assert.Equal([65, 60], sut.TranscriptionModels.Select(model => model.LanguageCount).ToArray());
        Assert.Equal("MAI-Transcribe-2.5", sut.SelectedModelId);
        Assert.False(sut.SupportsStreaming);
        Assert.False(sut.SupportsTranslation);
        Assert.True(sut.SupportsLanguageHints);
        Assert.True(sut.SupportsStructuredDictionaryTerms);
        Assert.Equal(new DictionaryTermsBudget(MaxTerms: 500, MaxTotalChars: 20_000), sut.DictionaryTermsBudget);
        Assert.Equal(65, sut.SupportedLanguages.Count);
        Assert.Contains("de", sut.SupportedLanguages);
        Assert.Contains("yue", sut.SupportedLanguages);
        Assert.Contains("cy", sut.SupportedLanguages);
    }

    [Fact]
    public void SupportedLanguagesAndBudget_SwitchWithSelectedModel()
    {
        using var sut = new MicrosoftAiPlugin();
        var mai25Languages = sut.SupportedLanguages.ToArray();

        sut.SelectModel("mai-transcribe-2");

        Assert.Equal("MAI-Transcribe-2", sut.SelectedModelId);
        Assert.Equal(60, sut.SupportedLanguages.Count);
        Assert.Equal(["cy", "hr", "jv", "my", "sr"], mai25Languages.Except(sut.SupportedLanguages).ToArray());
        Assert.Empty(sut.SupportedLanguages.Except(mai25Languages));
        Assert.Equal(new DictionaryTermsBudget(MaxTerms: 200, MaxTotalChars: 20_000), sut.DictionaryTermsBudget);
        Assert.Throws<ArgumentException>(() => sut.SelectModel("MAI-Transcribe-1.5"));
    }

    [Theory]
    [InlineData("typewhisper-speech", "https://typewhisper-speech.cognitiveservices.azure.com/")]
    [InlineData("https://eastus.api.cognitive.microsoft.com/", "https://eastus.api.cognitive.microsoft.com/")]
    [InlineData("https://example.services.ai.azure.com", "https://example.services.ai.azure.com/")]
    [InlineData("https://example.openai.azure.us", "https://example.openai.azure.us/")]
    public void NormalizeEndpoint_AcceptsResourceNamesAndAzureHosts(string input, string expected)
    {
        Assert.Equal(expected, MicrosoftAiPlugin.NormalizeEndpoint(input)?.AbsoluteUri);
    }

    [Theory]
    [InlineData("https://example.cognitiveservices.azure.com.evil.test")]
    [InlineData("https://example.cognitiveservices.azurе.com")]
    [InlineData("https://cognitiveservices.azure.com")]
    [InlineData("https://example.cognitiveservices.azure.com#fragment")]
    [InlineData("-resource")]
    [InlineData("resource-")]
    [InlineData("")]
    [InlineData("not a resource")]
    [InlineData("http://example.cognitiveservices.azure.com")]
    [InlineData("https://example.com")]
    [InlineData("https://example.cognitiveservices.azure.com/path")]
    [InlineData("https://user@example.cognitiveservices.azure.com")]
    [InlineData("https://example.cognitiveservices.azure.com?key=secret")]
    public void NormalizeEndpoint_RejectsUnsafeOrMalformedValues(string input)
    {
        Assert.Null(MicrosoftAiPlugin.NormalizeEndpoint(input));
    }

    [Fact]
    public void RegionalEndpointAvailability_IdentifiesUnsupportedRegions()
    {
        var ukSouth = MicrosoftAiPlugin.NormalizeEndpoint(
            "https://uksouth.api.cognitive.microsoft.com")!;
        var westEurope = MicrosoftAiPlugin.NormalizeEndpoint(
            "https://westeurope.api.cognitive.microsoft.com")!;
        var resource = MicrosoftAiPlugin.NormalizeEndpoint("speech-demo")!;

        Assert.Equal("uksouth", MicrosoftAiPlugin.GetRegionalEndpointRegion(ukSouth));
        Assert.Equal("uksouth", MicrosoftAiPlugin.GetUnsupportedMaiRegion(ukSouth));
        Assert.Equal("westeurope", MicrosoftAiPlugin.GetRegionalEndpointRegion(westEurope));
        Assert.Null(MicrosoftAiPlugin.GetUnsupportedMaiRegion(westEurope));
        Assert.Null(MicrosoftAiPlugin.GetRegionalEndpointRegion(resource));
    }

    [Fact]
    public async Task ConnectionAndSettings_ArePersistedAndReloaded()
    {
        var host = new TestPluginHostServices();
        using var sut = new MicrosoftAiPlugin();
        await sut.ActivateAsync(host);

        sut.SetEndpoint("speech-demo");
        await sut.SetApiKeyAsync(" azure-key ");
        sut.SetTranscriptStyle(MicrosoftAiTranscriptStyle.Verbatim);
        sut.SetSpeakerDiarizationEnabled(true);
        sut.SelectModel("MAI-Transcribe-2");
        await sut.SetBackupApiKeyAsync(" backup-key ");
        await sut.SetBackupEndpointAsync("https://swedencentral.api.cognitive.microsoft.com/");

        Assert.True(sut.IsConfigured);
        Assert.Equal("azure-key", host.Secrets["api-key"]);
        Assert.Equal("backup-key", host.Secrets["backup-api-key"]);
        Assert.Equal(
            "https://speech-demo.cognitiveservices.azure.com",
            host.GetSetting<string>("endpoint"));
        Assert.Equal(
            "https://swedencentral.api.cognitive.microsoft.com",
            host.GetSetting<string>("backupEndpoint"));
        Assert.Equal("verbatim", host.GetSetting<string>("transcriptStyle"));
        Assert.True(host.GetSetting<bool>("speakerDiarizationEnabled"));
        Assert.Equal("MAI-Transcribe-2", host.GetSetting<string>("selectedModel"));

        using var reloaded = new MicrosoftAiPlugin();
        await reloaded.ActivateAsync(host);
        Assert.True(reloaded.IsConfigured);
        Assert.Equal("MAI-Transcribe-2", reloaded.SelectedModelId);
        Assert.Equal(MicrosoftAiTranscriptStyle.Verbatim, reloaded.TranscriptStyle);
        Assert.Equal("true", await reloaded.GetSettingValueAsync("speakerDiarizationEnabled"));
        Assert.Equal("backup-key", await reloaded.GetSettingValueAsync("backup-api-key"));
        Assert.Equal("https://swedencentral.api.cognitive.microsoft.com",
            await reloaded.GetSettingValueAsync("backupEndpoint"));

        reloaded.SetEndpoint("");
        await reloaded.SetApiKeyAsync("");
        Assert.False(reloaded.IsConfigured);
        Assert.False(host.Secrets.ContainsKey("api-key"));
    }

    [Fact]
    public async Task TranscribeAsync_BuildsMultipartRequestAndParsesSpeakersAndTimings()
    {
        var handler = new CapturingHandler((request, body) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(
                "https://speech-demo.cognitiveservices.azure.com/speechtotext/transcriptions:transcribe?api-version=2025-10-15",
                request.RequestUri?.AbsoluteUri);
            Assert.True(request.Headers.TryGetValues("Ocp-Apim-Subscription-Key", out var keys));
            Assert.Equal("azure-key", Assert.Single(keys));
            Assert.False(request.Headers.Contains("Authorization"));
            Assert.Equal("multipart/form-data", request.Content?.Headers.ContentType?.MediaType);

            Assert.NotNull(body);
            Assert.Contains("name=definition", body);
            Assert.Contains("name=audio", body);
            Assert.Contains("filename=audio.wav", body);
            using var definition = ReadDefinition(request);
            var root = definition.RootElement;
            AssertCurrentEnhancedMode(root, "verbatim");
            Assert.Equal("de", Assert.Single(root.GetProperty("locales").EnumerateArray()).GetString());
            Assert.True(root.GetProperty("diarization").GetProperty("enabled").GetBoolean());
            Assert.Equal(["TypeWhisper", "Azure"], root.GetProperty("phraseList").GetProperty("phrases")
                .EnumerateArray().Select(phrase => phrase.GetString()!).ToArray());
            Assert.Equal("None", root.GetProperty("profanityFilterMode").GetString());
            return JsonResponse(SuccessResponse);
        });
        var host = ConfiguredHost();
        host.SetSetting("transcriptStyle", "verbatim");
        host.SetSetting("speakerDiarizationEnabled", true);
        using var client = new HttpClient(handler);
        using var sut = new MicrosoftAiPlugin(client);
        await sut.ActivateAsync(host);

        var result = await sut.TranscribeAsync(
            [1, 2, 3],
            "de_DE",
            translate: false,
            "TypeWhisper, Azure",
            CancellationToken.None);

        Assert.Equal("Speaker 1: Hallo Welt\nSpeaker 2: Willkommen", result.Text);
        Assert.Equal("de-DE", result.DetectedLanguage);
        Assert.Equal(2.75, result.DurationSeconds);
        Assert.Equal(2, result.Segments.Count);
        Assert.Equal("Speaker 1: Hallo Welt", result.Segments[0].Text);
        Assert.Equal(0.25, result.Segments[0].Start);
        Assert.Equal(1.75, result.Segments[0].End);
        Assert.Equal("Speaker 2: Willkommen", result.Segments[1].Text);
    }

    [Theory]
    [InlineData("MAI-Transcribe-2.5", "cy", "cy")]
    [InlineData("MAI-Transcribe-2", "cy", null)]
    [InlineData("MAI-Transcribe-2", "yue", "yue")]
    [InlineData("MAI-Transcribe-2", "de_DE", "de")]
    [InlineData("MAI-Transcribe-2", "EN", "en")]
    [InlineData("MAI-Transcribe-2", "no", "nb")]
    [InlineData("MAI-Transcribe-2", "nn-NO", "nb")]
    [InlineData("MAI-Transcribe-2", "tl", "fil")]
    [InlineData("MAI-Transcribe-2", "iw", "he")]
    [InlineData("MAI-Transcribe-2", "zh-Hans", "zh")]
    [InlineData("MAI-Transcribe-2", "zh_CN", "zh")]
    [InlineData("MAI-Transcribe-2", "zh-HK", null)]
    [InlineData("MAI-Transcribe-2", "zh-Hant", null)]
    [InlineData("MAI-Transcribe-2", "xx", null)]
    [InlineData("MAI-Transcribe-2", "auto", null)]
    public async Task TranscribeAsync_MapsLanguagesToMaiCodesAndTracesFallback(
        string modelId, string language, string? expectedLocale)
    {
        var handler = new CapturingHandler((request, body) =>
        {
            using var json = ReadDefinition(request);
            if (expectedLocale is null)
                Assert.False(json.RootElement.TryGetProperty("locales", out _));
            else
                Assert.Equal(expectedLocale, Assert.Single(json.RootElement.GetProperty("locales")
                    .EnumerateArray()).GetString());
            return JsonResponse(SuccessResponse);
        });
        var host = ConfiguredHost();
        using var sut = new MicrosoftAiPlugin(new HttpClient(handler));
        await sut.ActivateAsync(host);
        sut.SelectModel(modelId);

        await sut.TranscribeAsync([1], language, false, null, CancellationToken.None);

        var fallbackLogs = host.Logs.Where(log => log.Message.Contains("automatic detection")).ToArray();
        if (expectedLocale is null && language != "auto")
        {
            var log = Assert.Single(fallbackLogs);
            Assert.Equal(PluginLogLevel.Trace, log.Level);
            Assert.Contains(modelId, log.Message);
            Assert.Contains(language.Replace('_', '-'), log.Message);
        }
        else
            Assert.Empty(fallbackLogs);
    }

    [Theory]
    [InlineData(new[] { "de" }, null)]
    [InlineData(new[] { "de-DE", "de_AT" }, "de")]
    [InlineData(new[] { "de", "en" }, null)]
    [InlineData(new[] { "de", "xx" }, "de")]
    [InlineData(new[] { "", " " }, null)]
    public async Task LanguageHints_SendOneUsableHintAndOtherwiseDetect(string[] hints, string? expectedLocale)
    {
        var handler = new CapturingHandler((request, body) =>
        {
            using var definition = ReadDefinition(request);
            if (expectedLocale is null)
                Assert.False(definition.RootElement.TryGetProperty("locales", out _));
            else
                Assert.Equal(expectedLocale,
                    Assert.Single(definition.RootElement.GetProperty("locales").EnumerateArray()).GetString());
            return JsonResponse("""{"combinedPhrases":[{"text":"Hello"}],"phrases":[]}""");
        });
        using var client = new HttpClient(handler);
        using var sut = new MicrosoftAiPlugin(client);
        await sut.ActivateAsync(ConfiguredHost());

        await sut.TranscribeWithLanguageHintsAsync(
            [1],
            hints,
            false,
            null,
            CancellationToken.None);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, PluginRequestFailureKind.InvalidRequest)]
    [InlineData(HttpStatusCode.RequestTimeout, PluginRequestFailureKind.Timeout)]
    [InlineData(HttpStatusCode.Redirect, PluginRequestFailureKind.Unknown)]
    [InlineData(HttpStatusCode.Unauthorized, PluginRequestFailureKind.Authentication)]
    [InlineData(HttpStatusCode.Forbidden, PluginRequestFailureKind.Authentication)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, PluginRequestFailureKind.RequestTooLarge)]
    [InlineData(HttpStatusCode.TooManyRequests, PluginRequestFailureKind.RateLimit)]
    [InlineData(HttpStatusCode.InternalServerError, PluginRequestFailureKind.ServerError)]
    public async Task HttpFailures_AreMappedWithoutExposingCredentials(
        HttpStatusCode statusCode,
        PluginRequestFailureKind expectedKind)
    {
        var handler = new CapturingHandler((_, _) => new HttpResponseMessage(statusCode)
        {
            Content = new StringContent("""{"message":"request failed for azure-key"}"""),
        });
        using var client = new HttpClient(handler);
        using var sut = new MicrosoftAiPlugin(client);
        await sut.ActivateAsync(ConfiguredHost());

        var error = await Assert.ThrowsAsync<PluginRequestException>(() => sut.TranscribeAsync(
            [1], null, false, null, CancellationToken.None));
        Assert.Equal(expectedKind, error.FailureKind);
        Assert.Equal((int)statusCode, error.HttpStatusCode);
        Assert.DoesNotContain("azure-key", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HttpUnauthorized_UsesGermanCatalog()
    {
        var host = ConfiguredHost();
        host.Localization = new PluginLocalization(PluginDirectory(), "de");
        using var sut = new MicrosoftAiPlugin(new HttpClient(new CapturingHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.Unauthorized))));
        await sut.ActivateAsync(host);

        var error = await Assert.ThrowsAsync<PluginRequestException>(() =>
            sut.TranscribeAsync([1], null, false, null, CancellationToken.None));

        Assert.Equal(PluginRequestFailureKind.Authentication, error.FailureKind);
        Assert.Equal("Azure Speech hat den API-Key abgelehnt. Prüfe den Schlüssel und den Endpunkt der ausgewählten Speech-Ressource.",
            error.Message);
    }

    [Fact]
    public async Task TranscriptionErrors_WithoutLocalizationFallBackToKeys()
    {
        using var sut = new MicrosoftAiPlugin(new HttpClient(new FailIfCalledHandler()));
        var error = await Assert.ThrowsAsync<PluginRequestException>(() =>
            sut.TranscribeAsync([1], null, false, null, CancellationToken.None));
        Assert.Equal("Error.ConfigurationMissing", error.Message);
        var invalid = Assert.Throws<PluginRequestException>(() => MicrosoftAiPlugin.ParseResponse("{}"));
        Assert.Equal("Error.InvalidResponse", invalid.Message);
    }

    [Fact]
    public async Task UnsupportedRegionalEndpoint_ReturnsActionableGuidance()
    {
        var handler = new CapturingHandler((_, _) => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(
                "{\"code\":\"InvalidRequest\",\"message\":\"Enhanced mode with model is currently not supported yet.\"}"),
        });
        var host = ConfiguredHost("https://uksouth.api.cognitive.microsoft.com");
        using var client = new HttpClient(handler);
        using var sut = new MicrosoftAiPlugin(client);
        await sut.ActivateAsync(host);

        var error = await Assert.ThrowsAsync<PluginRequestException>(() => sut.TranscribeAsync(
            [1], "de", false, null, CancellationToken.None));
        Assert.Equal(host.Localization.GetString("Settings.RegionUnsupported", "uksouth", SupportedRegions),
            error.Message);
        Assert.DoesNotContain("azure-key", error.Message);
    }

    [Fact]
    public async Task ConfigurationTranslationAndDurationLimits_AreRejectedBeforeNetworking()
    {
        using var unconfigured = new MicrosoftAiPlugin(new HttpClient(new FailIfCalledHandler()));
        await unconfigured.ActivateAsync(new TestPluginHostServices());
        var missing = await Assert.ThrowsAsync<PluginRequestException>(() => unconfigured.TranscribeAsync(
            [1], null, false, null, CancellationToken.None));
        Assert.Equal(PluginRequestFailureKind.Configuration, missing.FailureKind);

        using var configured = new MicrosoftAiPlugin(new HttpClient(new FailIfCalledHandler()));
        await configured.ActivateAsync(ConfiguredHost());
        var translation = await Assert.ThrowsAsync<PluginRequestException>(() => configured.TranscribeAsync(
            [1], null, true, null, CancellationToken.None));
        Assert.Equal(PluginRequestFailureKind.InvalidRequest, translation.FailureKind);

        var duration = await Assert.ThrowsAsync<PluginRequestException>(() => configured.TranscribeAsync(
            LongDurationWav(), null, false, null, CancellationToken.None));
        Assert.Equal(PluginRequestFailureKind.RequestTooLarge, duration.FailureKind);
    }

    [Fact]
    public void PluginVersion_MatchesManifestVersion()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Join(PluginDirectory(), "manifest.json")));
        using var sut = new MicrosoftAiPlugin();
        Assert.Equal(manifest.RootElement.GetProperty("version").GetString(), sut.PluginVersion);
    }

    [Fact]
    public async Task Settings_RoundTripClampAndNotifyOnlyWhenConfigurednessChanges()
    {
        var host = new TestPluginHostServices();
        using var sut = new MicrosoftAiPlugin();
        await sut.ActivateAsync(host);
        Assert.Equal("false", await sut.GetSettingValueAsync("speakerDiarizationEnabled"));
        await sut.SetSettingValueAsync("endpoint", " speech-demo ");
        Assert.Equal(0, host.NotifyCapabilitiesChangedCount);
        await sut.SetSettingValueAsync("api-key", " azure-key ");
        Assert.Equal(1, host.NotifyCapabilitiesChangedCount);
        await sut.SetSettingValueAsync("api-key", "replacement");
        Assert.Equal(1, host.NotifyCapabilitiesChangedCount);
        Assert.Equal("replacement", await sut.GetSettingValueAsync("api-key"));
        Assert.Equal("https://speech-demo.cognitiveservices.azure.com", await sut.GetSettingValueAsync("endpoint"));
        await sut.SetSettingValueAsync("transcriptStyle", "verbatim");
        await sut.SetSettingValueAsync("speakerDiarizationEnabled", "true");
        Assert.Equal("verbatim", await sut.GetSettingValueAsync("transcriptStyle"));
        Assert.Equal("true", await sut.GetSettingValueAsync("speakerDiarizationEnabled"));
        await sut.SetSettingValueAsync("selectedModel", "MAI-Transcribe-2");
        Assert.Equal("true", await sut.GetSettingValueAsync("speakerDiarizationEnabled"));
        Assert.True(host.GetSetting<bool>("speakerDiarizationEnabled"));
        await sut.SetSettingValueAsync("selectedModel", "unknown");
        await sut.SetSettingValueAsync("selectedModel", "MAI-Transcribe-1.5");
        Assert.Equal("MAI-Transcribe-2", await sut.GetSettingValueAsync("selectedModel"));
        Assert.Throws<ArgumentException>(() => sut.SelectModel("unknown"));
        await sut.SetSettingValueAsync("transcriptStyle", null);
        Assert.Equal("clean", await sut.GetSettingValueAsync("transcriptStyle"));
        await sut.SetSettingValueAsync("endpoint", " invalid endpoint ");
        Assert.Equal("invalid endpoint", await sut.GetSettingValueAsync("endpoint"));
        await sut.SetSettingValueAsync("api-key", null);
        Assert.Null(await sut.GetSettingValueAsync("api-key"));
        Assert.Empty(host.Secrets);
        Assert.Null(await sut.GetSettingValueAsync("unknown"));
    }

    [Theory]
    [InlineData("", "", "", "", true, "Settings.Removed")]
    [InlineData("bad endpoint", "key", "", "", false, "Settings.InvalidEndpoint")]
    [InlineData("", "key", "", "", false, "Settings.InvalidEndpoint")]
    [InlineData("", "", "backup-speech", "backup-key", false, "Settings.InvalidEndpoint")]
    [InlineData("speech-demo", "", "", "", false, "Settings.ApiKeyRequired")]
    [InlineData("https://uksouth.api.cognitive.microsoft.com", "key", "", "", false, "Settings.RegionUnsupported")]
    [InlineData("speech-demo", "key", "bad endpoint", "backup-key", false, "Settings.InvalidBackupEndpoint")]
    [InlineData("speech-demo", "key", "backup-speech", "", false, "Settings.BackupApiKeyRequired")]
    [InlineData("speech-demo", "key", "https://uksouth.api.cognitive.microsoft.com", "backup-key", false, "Settings.BackupCheckFailed")]
    public async Task ValidateAsync_ValidatesConnectionBeforeNetworking(
        string endpoint, string key, string backupEndpoint, string backupKey, bool success, string messageKey)
    {
        var host = new TestPluginHostServices();
        using var sut = new MicrosoftAiPlugin(new HttpClient(new FailIfCalledHandler()));
        await sut.ActivateAsync(host);
        // Saved in definition order, as the host does: each key before its endpoint.
        await sut.SetSettingValueAsync("api-key", key);
        await sut.SetSettingValueAsync("endpoint", endpoint);
        await sut.SetSettingValueAsync("backup-api-key", backupKey);
        await sut.SetSettingValueAsync("backupEndpoint", backupEndpoint);
        var result = await sut.ValidateAsync();
        Assert.NotNull(result);
        Assert.Equal(success, result.IsSuccess);
        var regionMessage = host.Localization.GetString("Settings.RegionUnsupported", "uksouth", SupportedRegions);
        var expected = messageKey switch
        {
            "Settings.RegionUnsupported" => regionMessage,
            "Settings.BackupCheckFailed" => host.Localization.GetString(messageKey, regionMessage),
            _ => host.Localization.GetString(messageKey),
        };
        Assert.Equal(expected, result.Message);
    }

    [Theory]
    [InlineData("centralindia")]
    [InlineData("centralus")]
    [InlineData("eastus")]
    [InlineData("northeurope")]
    [InlineData("southeastasia")]
    [InlineData("swedencentral")]
    [InlineData("westeurope")]
    [InlineData("westus")]
    [InlineData("westus2")]
    public async Task ValidateAsync_SendsSilenceToSupportedMaiRegions(string region)
    {
        var endpoint = $"https://{region}.api.cognitive.microsoft.com";
        Assert.Null(MicrosoftAiPlugin.GetUnsupportedMaiRegion(new Uri(endpoint)));
        var requests = new List<string>();
        var handler = new CapturingHandler((request, body) =>
        {
            requests.Add(request.RequestUri!.Host);
            using var definition = ReadDefinition(request);
            AssertCurrentEnhancedMode(definition.RootElement, "clean");
            Assert.False(definition.RootElement.TryGetProperty("locales", out _));
            Assert.False(definition.RootElement.TryGetProperty("phraseList", out _));
            var form = Assert.IsType<MultipartFormDataContent>(request.Content);
            var audio = Assert.Single(form, part => part.Headers.ContentDisposition?.Name?.Trim('"') == "audio");
            Assert.Equal(MicrosoftAiPlugin.Silence, audio.ReadAsByteArrayAsync().GetAwaiter().GetResult());
            return JsonResponse("""{"durationMilliseconds":500,"combinedPhrases":[],"phrases":[]}""");
        });
        using var sut = new MicrosoftAiPlugin(new HttpClient(handler));
        var host = ConfiguredHost(endpoint);
        await sut.ActivateAsync(host);

        var result = await sut.ValidateAsync();

        Assert.NotNull(result);
        Assert.True(result.IsSuccess);
        Assert.Equal(host.Localization.GetString("Settings.ConnectionVerified", "MAI Transcribe 2.5"), result.Message);
        Assert.Equal($"{region}.api.cognitive.microsoft.com", Assert.Single(requests));
    }

    [Theory]
    [InlineData(false, false, "Settings.BothConnectionsVerified")]
    [InlineData(true, false, "primary")]
    [InlineData(false, true, "Settings.BackupCheckFailed")]
    public async Task ValidateAsync_ChecksTheBackupEndpointToo(bool primaryFails, bool backupFails, string outcome)
    {
        var hosts = new List<string>();
        var handler = new CapturingHandler((request, _) =>
        {
            var requestHost = request.RequestUri!.Host;
            hosts.Add(requestHost);
            var backup = requestHost.StartsWith("swedencentral", StringComparison.Ordinal);
            Assert.Equal(backup ? "backup-key" : "azure-key",
                Assert.Single(request.Headers.GetValues("Ocp-Apim-Subscription-Key")));
            return (backup ? backupFails : primaryFails)
                ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
                : JsonResponse("""{"phrases":[]}""");
        });
        var host = ConfiguredHost(backupEndpoint: "https://swedencentral.api.cognitive.microsoft.com");
        host.SetSetting("selectedModel", "MAI-Transcribe-2");
        using var sut = new MicrosoftAiPlugin(new HttpClient(handler));
        await sut.ActivateAsync(host);

        var result = await sut.ValidateAsync();

        Assert.NotNull(result);
        var authentication = host.Localization.GetString("Error.Authentication");
        var (success, message, calls) = outcome switch
        {
            "Settings.BothConnectionsVerified" => (true, host.Localization.GetString(outcome, "MAI Transcribe 2"), 2),
            "primary" => (false, authentication, 1),
            _ => (false, host.Localization.GetString(outcome, authentication), 2),
        };
        Assert.Equal(success, result.IsSuccess);
        Assert.Equal(message, result.Message);
        Assert.Equal(calls, hosts.Count);
    }

    [Fact]
    public void SettingsDefinitions_UseInjectedLocalizationAndExpectedKindsAndOrder()
    {
        using var sut = new MicrosoftAiPlugin();
        var localization = new PluginLocalization(PluginDirectory(), "de");
        sut.SetLocalization(localization);
        var definitions = sut.GetSettingDefinitions();
        Assert.Equal(["api-key", "endpoint", "selectedModel", "transcriptStyle", "speakerDiarizationEnabled",
                "backup-api-key", "backupEndpoint"],
            definitions.Select(definition => definition.Key).ToArray());
        Assert.Equal([PluginSettingKind.Secret, PluginSettingKind.Text, PluginSettingKind.Dropdown,
            PluginSettingKind.Dropdown, PluginSettingKind.Boolean, PluginSettingKind.Secret, PluginSettingKind.Text],
            definitions.Select(definition => definition.Kind).ToArray());
        Assert.True(definitions[0].IsSecret);
        Assert.True(definitions[5].IsSecret);
        Assert.Equal(localization.GetString("Settings.BackupEndpointPlaceholder"), definitions[6].Placeholder);
        Assert.Equal(["MAI-Transcribe-2.5", "MAI-Transcribe-2"],
            definitions[2].Options!.Select(option => option.Value).ToArray());
        Assert.Equal(localization.GetString("Settings.ApiKey"), definitions[0].Label);
        Assert.Equal(localization.GetString("Settings.EndpointPlaceholder"), definitions[1].Placeholder);
        Assert.All(definitions, definition => Assert.False(string.IsNullOrWhiteSpace(definition.Description)));
        Assert.Equal(["clean", "verbatim"], definitions[3].Options!.Select(option => option.Value).ToArray());
        Assert.Equal(LanguageSelectionSupport.Supported, sut.AutomaticDetectionSupport);
        Assert.Equal(LanguageSelectionSupport.Supported, sut.ExplicitSelectionSupport);
    }

    [Fact]
    public void Localization_AllLocalesHaveMatchingTranslatedKeysAndPlaceholders()
    {
        var english = JsonSerializer.Deserialize<Dictionary<string, string>>(
            File.ReadAllText(Path.Join(PluginDirectory(), "Localization", "en.json")))!;
        foreach (var locale in (string[])["en", "de", "es", "ja", "ru", "zh"])
        {
            var values = JsonSerializer.Deserialize<Dictionary<string, string>>(
                File.ReadAllText(Path.Join(PluginDirectory(), "Localization", locale + ".json")))!;
            Assert.Equal(english.Keys.Order(), values.Keys.Order());
            var localization = new PluginLocalization(PluginDirectory(), locale);
            foreach (var (key, value) in values)
            {
                Assert.False(string.IsNullOrWhiteSpace(value));
                Assert.NotEqual(key, localization.GetString(key));
            }
            Assert.Equal("Microsoft AI", values["Manifest.Name"]);
            Assert.Contains("{0}", values["Settings.RegionUnsupported"]);
            Assert.Contains("{1}", values["Settings.RegionUnsupported"]);
            Assert.Contains("{0}", values["Error.HttpFailure"]);
            Assert.Contains("{1}", values["Error.HttpFailure"]);
            Assert.Contains("{0}", values["Transcript.SpeakerLabel"]);
            foreach (var key in (string[])["Settings.BackupCheckFailed", "Settings.ConnectionVerified",
                         "Settings.BothConnectionsVerified"])
                Assert.Contains("{0}", values[key]);
            if (locale == "en")
                continue;
            foreach (var key in english.Keys.Where(key => key.StartsWith("Error.", StringComparison.Ordinal)))
                Assert.NotEqual(english[key], values[key]);
            Assert.NotEqual(english["Manifest.Description"], values["Manifest.Description"]);
            Assert.NotEqual(english["Settings.EndpointHint"], values["Settings.EndpointHint"]);
            Assert.NotEqual(english["Transcript.SpeakerLabel"], values["Transcript.SpeakerLabel"]);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" auto ")]
    public async Task AutomaticLanguage_OmitsLocaleAndUsesCleanCurrentModel(string? language)
    {
        using var sut = new MicrosoftAiPlugin(new HttpClient(new CapturingHandler((request, body) =>
        {
            using var definition = ReadDefinition(request);
            var root = definition.RootElement;
            AssertCurrentEnhancedMode(root, "clean");
            Assert.False(root.TryGetProperty("locales", out _));
            Assert.False(root.TryGetProperty("diarization", out _));
            Assert.False(root.TryGetProperty("phraseList", out _));
            Assert.Equal("None", root.GetProperty("profanityFilterMode").GetString());
            return JsonResponse("""{"phrases":[]}""");
        })));
        await sut.ActivateAsync(ConfiguredHost());
        await sut.TranscribeAsync([1], language, false, null, CancellationToken.None);
    }

    [Theory]
    [InlineData("MAI-Transcribe-2.5", 500)]
    [InlineData("MAI-Transcribe-2", 200)]
    public async Task DictionaryTerms_AreTrimmedDeduplicatedAndClippedToTheModelBudget(string modelId, int maxTerms)
    {
        string[] prompts = [" TypeWhisper, typewhisper\rAzure\n azure , ",
            string.Join(',', Enumerable.Range(0, 501).Select(index => $"term{index}")),
            new string('a', 9_999) + "," + new string('b', 9_999) + ",overflow",
            PluginTranscriptionPrompt.Encode("Contoso", ["Washington, D.C.", "contoso", "Azure"])!];
        string[][] expected = [["TypeWhisper", "Azure"],
            [.. Enumerable.Range(0, maxTerms).Select(index => $"term{index}")],
            [new string('a', 9_999), new string('b', 9_999)],
            ["Contoso", "Washington, D.C.", "Azure"]];
        for (var index = 0; index < prompts.Length; index++)
        {
            var expectedTerms = expected[index];
            Task<string>? definitionJson = null;
            using var sut = new MicrosoftAiPlugin(new HttpClient(new CapturingHandler((request, _) =>
            {
                var form = Assert.IsType<MultipartFormDataContent>(request.Content);
                var definition = form.First(part => part.Headers.ContentDisposition?.Name?.Trim('"') == "definition");
                definitionJson = definition.ReadAsStringAsync();
                return JsonResponse("""{"phrases":[]}""");
            })));
            await sut.ActivateAsync(ConfiguredHost());
            sut.SelectModel(modelId);
            await sut.TranscribeAsync([1], null, false, prompts[index], CancellationToken.None);
            Assert.NotNull(definitionJson);
            using var document = JsonDocument.Parse(await definitionJson);
            Assert.Equal(expectedTerms, document.RootElement.GetProperty("phraseList").GetProperty("phrases")
                .EnumerateArray().Select(term => term.GetString()).ToArray());
        }
    }

    [Theory]
    [InlineData("429")]
    [InlineData("408")]
    [InlineData("500")]
    [InlineData("503")]
    [InlineData("network")]
    [InlineData("timeout")]
    public async Task BackupEndpoint_TakesRequestsThePrimaryRefusesForCapacity(string failure)
    {
        var hosts = new List<string>();
        var handler = new CapturingHandler((request, _) =>
        {
            hosts.Add(request.RequestUri!.Host);
            if (hosts.Count == 1)
            {
                return failure switch
                {
                    "network" => throw new HttpRequestException("refused"),
                    "timeout" => throw new OperationCanceledException(),
                    _ => new HttpResponseMessage((HttpStatusCode)int.Parse(failure)),
                };
            }
            Assert.Equal("backup-key", Assert.Single(request.Headers.GetValues("Ocp-Apim-Subscription-Key")));
            using var definition = ReadDefinition(request);
            Assert.Equal("Azure", Assert.Single(definition.RootElement.GetProperty("phraseList")
                .GetProperty("phrases").EnumerateArray()).GetString());
            return JsonResponse(SuccessResponse);
        });
        var host = ConfiguredHost(backupEndpoint: "backup-speech");
        using var sut = new MicrosoftAiPlugin(new HttpClient(handler));
        await sut.ActivateAsync(host);

        var result = await sut.TranscribeAsync([1], null, false, "Azure", CancellationToken.None);

        Assert.Equal("Speaker 1: Hallo Welt\nSpeaker 2: Willkommen", result.Text);
        Assert.Equal(["speech-demo.cognitiveservices.azure.com", "backup-speech.cognitiveservices.azure.com"], hosts);
        var warning = Assert.Single(host.Logs, log => log.Level == PluginLogLevel.Warning);
        Assert.Contains("backup endpoint", warning.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, PluginRequestFailureKind.InvalidRequest)]
    [InlineData(HttpStatusCode.Unauthorized, PluginRequestFailureKind.Authentication)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, PluginRequestFailureKind.RequestTooLarge)]
    public async Task BackupEndpoint_IsNotUsedWhenThePrimaryRejectsTheRequest(
        HttpStatusCode statusCode, PluginRequestFailureKind expectedKind)
    {
        var calls = 0;
        var handler = new CapturingHandler((_, _) =>
        {
            calls++;
            return new HttpResponseMessage(statusCode);
        });
        using var sut = new MicrosoftAiPlugin(new HttpClient(handler));
        await sut.ActivateAsync(ConfiguredHost(backupEndpoint: "backup-speech"));

        var error = await Assert.ThrowsAsync<PluginRequestException>(() =>
            sut.TranscribeAsync([1], null, false, null, CancellationToken.None));

        Assert.Equal(expectedKind, error.FailureKind);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task BackupEndpoint_SurfacesItsOwnFailureWhenBothRefuse()
    {
        var hosts = new List<string>();
        var handler = new CapturingHandler((request, _) =>
        {
            hosts.Add(request.RequestUri!.Host);
            if (hosts.Count == 1)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
            return response;
        });
        using var sut = new MicrosoftAiPlugin(new HttpClient(handler));
        await sut.ActivateAsync(ConfiguredHost(backupEndpoint: "backup-speech"));

        var error = await Assert.ThrowsAsync<PluginRequestException>(() =>
            sut.TranscribeAsync([1], null, false, null, CancellationToken.None));

        Assert.Equal(PluginRequestFailureKind.RateLimit, error.FailureKind);
        Assert.Equal(TimeSpan.FromSeconds(30), error.RetryAfter);
        Assert.Equal(2, hosts.Count);
    }

    [Fact]
    public async Task BackupEndpoint_NeedsItsKeyAndCallerCancellationSkipsIt()
    {
        var calls = 0;
        using var cancellation = new CancellationTokenSource();
        var handler = new CapturingHandler((_, _) =>
        {
            calls++;
            // ReSharper disable once AccessToDisposedClosure -- the handler runs inside the awaited request.
            cancellation.Cancel();
            // ReSharper disable once AccessToDisposedClosure -- the handler runs inside the awaited request.
            throw new OperationCanceledException(cancellation.Token);
        });
        using var sut = new MicrosoftAiPlugin(new HttpClient(handler));
        await sut.ActivateAsync(ConfiguredHost(backupEndpoint: "backup-speech"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sut.TranscribeAsync([1], null, false, null, cancellation.Token));
        Assert.Equal(1, calls);

        var noBackupKey = ConfiguredHost(backupEndpoint: "backup-speech");
        noBackupKey.Secrets.Remove("backup-api-key");
        var withoutKeyCalls = 0;
        using var withoutKey = new MicrosoftAiPlugin(new HttpClient(new CapturingHandler((_, _) =>
        {
            withoutKeyCalls++;
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        })));
        await withoutKey.ActivateAsync(noBackupKey);
        var error = await Assert.ThrowsAsync<PluginRequestException>(() =>
            withoutKey.TranscribeAsync([1], null, false, null, CancellationToken.None));
        Assert.Equal(PluginRequestFailureKind.ServerError, error.FailureKind);
        Assert.Equal(1, withoutKeyCalls);
    }

    [Fact]
    public async Task EmptyingTheBackupEndpoint_DeletesItsKey()
    {
        var host = ConfiguredHost(backupEndpoint: "backup-speech");
        using var sut = new MicrosoftAiPlugin();
        await sut.ActivateAsync(host);
        Assert.Equal("backup-key", await sut.GetSettingValueAsync("backup-api-key"));

        // The host resubmits the loaded key before the emptied endpoint.
        await sut.SetSettingValueAsync("backup-api-key", "backup-key");
        await sut.SetSettingValueAsync("backupEndpoint", " ");

        Assert.Equal("", host.GetSetting<string>("backupEndpoint"));
        Assert.False(host.Secrets.ContainsKey("backup-api-key"));
        Assert.Null(await sut.GetSettingValueAsync("backup-api-key"));
        Assert.Equal("azure-key", host.Secrets["api-key"]);
        Assert.True(sut.IsConfigured);
    }

    [Fact]
    public async Task AudioSizeLimit_IsRejectedBeforeNetworking()
    {
        using var sut = new MicrosoftAiPlugin(new HttpClient(new FailIfCalledHandler()));
        await sut.ActivateAsync(ConfiguredHost());
        var error = await Assert.ThrowsAsync<PluginRequestException>(() => sut.TranscribeAsync(
            new byte[MicrosoftAiPlugin.MaximumAudioBytes], null, false, null, CancellationToken.None));
        Assert.Equal(PluginRequestFailureKind.RequestTooLarge, error.FailureKind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RateLimit_PreservesRetryAfter(bool dateHeader)
    {
        using var sut = new MicrosoftAiPlugin(new HttpClient(new CapturingHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = dateHeader
                ? new System.Net.Http.Headers.RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddSeconds(60))
                : new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(60));
            return response;
        })));
        await sut.ActivateAsync(ConfiguredHost());
        var error = await Assert.ThrowsAsync<PluginRequestException>(() => sut.TranscribeAsync(
            [1], null, false, null, CancellationToken.None));
        Assert.NotNull(error.RetryAfter);
        Assert.InRange(error.RetryAfter.Value.TotalSeconds, 55, 60);
    }

    [Theory]
    [InlineData(null, "Speaker")]
    [InlineData("de", "Sprecher")]
    public void ParseResponse_LocalizesNumericSpeakerLabels(string? locale, string speakerLabel)
    {
        var localization = locale is null ? null : new PluginLocalization(PluginDirectory(), locale);
        var result = MicrosoftAiPlugin.ParseResponse(SuccessResponse, localization);

        Assert.Equal($"{speakerLabel} 1: Hallo Welt\n{speakerLabel} 2: Willkommen", result.Text);
        Assert.Collection(result.Segments,
            segment => Assert.Equal($"{speakerLabel} 1: Hallo Welt", segment.Text),
            segment => Assert.Equal($"{speakerLabel} 2: Willkommen", segment.Text));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"phrases\":null}")]
    [InlineData("{\"combinedPhrases\":null}")]
    [InlineData("{\"phrases\":{}}")]
    public void ParseResponse_RejectsMissingResultArrays(string json)
    {
        var error = Assert.Throws<PluginRequestException>(() => MicrosoftAiPlugin.ParseResponse(json));
        Assert.Equal(PluginRequestFailureKind.OutputIncomplete, error.FailureKind);
    }

    [Theory]
    [InlineData("{\"phrases\":[]}")]
    [InlineData("{\"combinedPhrases\":[]}")]
    [InlineData("{\"phrases\":null,\"combinedPhrases\":[]}")]
    [InlineData("{\"phrases\":[{\"text\":\"\"}]}")]
    [InlineData("{\"combinedPhrases\":[{\"text\":\"\"}]}")]
    public void ParseResponse_EmptyResultArraysAreSilence(string json)
    {
        var result = MicrosoftAiPlugin.ParseResponse(json);
        Assert.Equal("", result.Text);
        Assert.Empty(result.Segments);
    }

    [Theory]
    [InlineData("{\"phrases\":[{}]}")]
    [InlineData("{\"phrases\":[null]}")]
    [InlineData("{\"phrases\":[1]}")]
    [InlineData("{\"phrases\":[{\"text\":null}]}")]
    [InlineData("{\"phrases\":[{\"text\":1}]}")]
    [InlineData("{\"combinedPhrases\":[{\"channel\":0}]}")]
    [InlineData("{\"combinedPhrases\":[null]}")]
    [InlineData("{\"combinedPhrases\":[1]}")]
    [InlineData("{\"combinedPhrases\":[{\"text\":null}]}")]
    [InlineData("{\"combinedPhrases\":[{\"text\":1}]}")]
    [InlineData("{\"phrases\":[{\"text\":\"valid\",\"speaker\":1}],\"combinedPhrases\":[{}]}")]
    public void ParseResponse_RejectsMalformedPhraseEntries(string json)
    {
        var error = Assert.Throws<PluginRequestException>(() => MicrosoftAiPlugin.ParseResponse(json));
        Assert.Equal(PluginRequestFailureKind.OutputIncomplete, error.FailureKind);
    }

    [Fact]
    public void ParseResponse_UsesCombinedPhrasesWithoutSpeakers()
    {
        var result = MicrosoftAiPlugin.ParseResponse("""
            {"combinedPhrases":[{"text":" Combined text "},{"text":"Second channel"}],
             "phrases":[{"text":"segment","offsetMilliseconds":1000,"durationMilliseconds":2000,"speaker":"unknown"}]}
            """);
        Assert.Equal("Combined text\nSecond channel", result.Text);
        Assert.Equal(3, result.DurationSeconds);
        Assert.Equal("segment", Assert.Single(result.Segments).Text);
        var error = Assert.Throws<PluginRequestException>(() => MicrosoftAiPlugin.ParseResponse("not json"));
        Assert.Equal(PluginRequestFailureKind.OutputIncomplete, error.FailureKind);
    }

    [Theory]
    [InlineData("MAI-Transcribe-1.5")]
    [InlineData("unknown")]
    [InlineData("mai-transcribe-2-preview")]
    public async Task Activation_MovesRetiredAndUnknownModelsToMai25AndKeepsDiarization(string storedModel)
    {
        var host = ConfiguredHost();
        host.SetSetting("selectedModel", storedModel);
        host.SetSetting("speakerDiarizationEnabled", true);
        using var sut = new MicrosoftAiPlugin();
        await sut.ActivateAsync(host);
        Assert.Equal("MAI-Transcribe-2.5", sut.SelectedModelId);
        Assert.Equal(sut.SelectedModelId, host.GetSetting<string>("selectedModel"));
        Assert.Equal("true", await sut.GetSettingValueAsync("speakerDiarizationEnabled"));

        host.SetSetting("selectedModel", "mai-transcribe-2");
        using var reloaded = new MicrosoftAiPlugin();
        await reloaded.ActivateAsync(host);
        Assert.Equal("MAI-Transcribe-2", reloaded.SelectedModelId);
    }

    private static JsonDocument ReadDefinition(HttpRequestMessage request)
    {
        var form = Assert.IsType<MultipartFormDataContent>(request.Content);
        var definition = Assert.Single(form, part => part.Headers.ContentDisposition?.Name?.Trim('"') == "definition");
        return JsonDocument.Parse(definition.ReadAsStringAsync().GetAwaiter().GetResult());
    }

    private static void AssertCurrentEnhancedMode(JsonElement root, string style)
    {
        var enhanced = root.GetProperty("enhancedMode");
        Assert.True(enhanced.GetProperty("enabled").GetBoolean());
        Assert.Equal("MAI-Transcribe-2.5", enhanced.GetProperty("model").GetString());
        var options = enhanced.GetProperty("modelOptions");
        Assert.Equal("segment", options.GetProperty("timestamps").GetString());
        Assert.Equal(style, options.GetProperty("transcribeStyle").GetString());
        Assert.False(enhanced.TryGetProperty("transcribeStyle", out _));
        Assert.False(enhanced.TryGetProperty("timestamps", out _));
        Assert.False(root.TryGetProperty("transcribeStyle", out _));
    }

    private static string PluginDirectory([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Join(Path.GetDirectoryName(thisFile)!, "..", "..",
            "plugins", "TypeWhisper.Plugin.MicrosoftAi"));

    private const string SuccessResponse = """
        {
          "durationMilliseconds":2750,
          "combinedPhrases":[{"channel":0,"text":"Hallo Welt Willkommen"}],
          "phrases":[
            {"offsetMilliseconds":250,"durationMilliseconds":1500,"text":"Hallo Welt","locale":"de-DE","speaker":1},
            {"offsetMilliseconds":1750,"durationMilliseconds":1000,"text":"Willkommen","locale":"de-DE","speaker":"2"}
          ]
        }
        """;

    private const string SupportedRegions =
        "centralindia, centralus, eastus, northeurope, southeastasia, swedencentral, westeurope, westus, westus2";

    private static TestPluginHostServices ConfiguredHost(
        string endpoint = "https://speech-demo.cognitiveservices.azure.com",
        string? backupEndpoint = null)
    {
        var host = new TestPluginHostServices
        {
            Secrets = { ["api-key"] = "azure-key" },
        };
        host.SetSetting("endpoint", endpoint);
        if (backupEndpoint is null)
            return host;
        host.Secrets["backup-api-key"] = "backup-key";
        host.SetSetting("backupEndpoint", backupEndpoint);
        return host;
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private static byte[] LongDurationWav()
    {
        const int byteRate = 10;
        const int dataSize = byteRate * 7200;
        var bytes = new byte[44 + dataSize];
        "RIFF"u8.CopyTo(bytes.AsSpan(0));
        BitConverter.GetBytes(bytes.Length - 8).CopyTo(bytes, 4);
        "WAVEfmt "u8.CopyTo(bytes.AsSpan(8));
        BitConverter.GetBytes(16).CopyTo(bytes, 16);
        BitConverter.GetBytes((short)1).CopyTo(bytes, 20);
        BitConverter.GetBytes((short)1).CopyTo(bytes, 22);
        BitConverter.GetBytes(5).CopyTo(bytes, 24);
        BitConverter.GetBytes(byteRate).CopyTo(bytes, 28);
        BitConverter.GetBytes((short)2).CopyTo(bytes, 32);
        BitConverter.GetBytes((short)16).CopyTo(bytes, 34);
        "data"u8.CopyTo(bytes.AsSpan(36));
        BitConverter.GetBytes(dataSize).CopyTo(bytes, 40);
        return bytes;
    }

    private sealed class CapturingHandler(
        Func<HttpRequestMessage, string, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? ""
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return responder(request, body);
        }
    }

    private sealed class FailIfCalledHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            throw new Xunit.Sdk.XunitException("HTTP should not have been called.");
    }

    private sealed class TestPluginHostServices : IPluginHostServices
    {
        private readonly Dictionary<string, JsonElement> _settings = [];

        public Dictionary<string, string?> Secrets { get; } = [];
        public int NotifyCapabilitiesChangedCount { get; private set; }
        public List<(PluginLogLevel Level, string Message)> Logs { get; } = [];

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
                ? value.Deserialize<T>()
                : default;

        public void SetSetting<T>(string key, T value) =>
            _settings[key] = JsonSerializer.SerializeToElement(value);

        public string PluginDataDirectory => Path.GetTempPath();
        public string? ActiveAppProcessName => null;
        public string? ActiveAppName => null;
        public IPluginEventBus EventBus { get; } = new TestPluginEventBus();
        public IReadOnlyList<string> AvailableProfileNames => [];
        public void Log(PluginLogLevel level, string message) => Logs.Add((level, message));
        public void NotifyCapabilitiesChanged() => NotifyCapabilitiesChangedCount++;
        public IPluginLocalization Localization { get; set; } = new PluginLocalization(PluginDirectory(), "en");
    }

    private sealed class TestPluginEventBus : IPluginEventBus
    {
        public void Publish<T>(T pluginEvent) where T : PluginEvent { }
        public IDisposable Subscribe<T>(Func<T, Task> handler) where T : PluginEvent => new NoOpDisposable();
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public void Dispose() { }
    }
}
