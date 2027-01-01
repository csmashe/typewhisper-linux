using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using TypeWhisper.Linux.Services;
using TypeWhisper.Plugin.SmallestAi;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

// The CapturingHandler lambdas assert on the outgoing 'request' and 'body'
// (method, URI, headers, payload) and return a canned response. ReSharper reads
// xUnit asserts as precondition checks and concludes these parameters are only
// validated, never used — but asserting on the request is exactly what these
// tests verify, so the inspection is a false positive here.
// ReSharper disable ParameterOnlyUsedForPreconditionCheck.Local

namespace TypeWhisper.PluginSystem.Tests;

public partial class SmallestAiPluginTests
{
    [Fact]
    public Task RequestFailures_AreClassified() =>
        ProviderFailureAssertions.VerifyAsync<SmallestAiPlugin>();


    [Fact]
    public void PluginVersion_MatchesManifestVersion()
    {
        var manifest = LoadManifest();
        var sut = new SmallestAiPlugin();

        Assert.Equal(manifest.GetProperty("version").GetString(), sut.PluginVersion);
    }

    [Fact]
    public void Manifest_AdvertisesSmallestAiPluginIdentity()
    {
        var manifest = LoadManifest();

        Assert.Equal("com.typewhisper.smallest-ai", manifest.GetProperty("id").GetString());
        Assert.Equal("Smallest AI", manifest.GetProperty("name").GetString());
        Assert.Equal(["transcription", "tts"], manifest.GetProperty("categories").EnumerateArray().Select(e => e.GetString()!).ToArray());
        Assert.Equal(
            "TypeWhisper.Plugin.SmallestAi.dll",
            manifest.GetProperty("assemblyName").GetString()
        );
        Assert.Equal(
            "TypeWhisper.Plugin.SmallestAi.SmallestAiPlugin",
            manifest.GetProperty("pluginClass").GetString()
        );
    }

    [Fact]
    public void Localization_ProvidesApiKeyLabelAndGermanDiacritics()
    {
        var en = LoadLocalization("en");
        var de = LoadLocalization("de");

        Assert.Equal("API key", en.GetProperty("Settings.ApiKey").GetString());
        Assert.Equal("API-Schlüssel", de.GetProperty("Settings.ApiKey").GetString());
        Assert.Equal("Sprechgeschwindigkeit", de.GetProperty("Settings.SpeechSpeed").GetString());
        Assert.Equal("API-Schlüssel ist ungültig.", de.GetProperty("Settings.ApiKeyInvalid").GetString());
    }

    [Fact]
    public async Task ActivateAsync_RestoresApiKeyAndExposesPulseModelAndDefaultVoice()
    {
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "smallest-key" } };

        var sut = new SmallestAiPlugin();
        await sut.ActivateAsync(host);

        Assert.Equal("com.typewhisper.smallest-ai", sut.PluginId);
        Assert.Equal("Smallest AI", sut.PluginName);
        Assert.Equal("smallest-ai", sut.ProviderId);
        Assert.Equal("Smallest AI", sut.ProviderDisplayName);
        Assert.True(sut.IsConfigured);
        Assert.True(sut.SupportsStreaming);
        Assert.False(sut.SupportsTranslation);
        Assert.Equal("pulse", sut.SelectedModelId);
        Assert.Equal(["pulse"], sut.TranscriptionModels.Select(m => m.Id).ToArray());
        var voice = Assert.Single(sut.AvailableVoices);
        Assert.Equal("lightning_v3.1_pro:magnus", voice.Id);
        Assert.Null(sut.SelectedVoiceId);
    }

    [Fact]
    public async Task SetApiKeyAsync_NotifiesOnlyWhenConfigurationStateChanges()
    {
        var host = new TestPluginHostServices();
        var sut = new SmallestAiPlugin();
        await sut.ActivateAsync(host);

        await sut.SetApiKeyAsync(" smallest-key ");
        await sut.SetApiKeyAsync("smallest-key");
        await sut.SetApiKeyAsync("");

        Assert.Equal(2, host.NotifyCapabilitiesChangedCount);
        Assert.False(host.Secrets.ContainsKey("api-key"));
    }

    [Fact]
    public async Task SetApiKeyAsync_SerializesConcurrentSecretWrites()
    {
        var host = new TestPluginHostServices
        {
            SecretWriteDelay = TimeSpan.FromMilliseconds(30),
        };
        var sut = new SmallestAiPlugin();
        await sut.ActivateAsync(host);

        await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(i => sut.SetApiKeyAsync($"smallest-key-{i}")));

        Assert.Equal(1, host.MaxConcurrentSecretWrites);
    }

    [Fact]
    public async Task SettingsProvider_DefinesApiKeySecretAndSpeechSpeedAndRoundTripsValues()
    {
        var host = new TestPluginHostServices();
        var sut = new SmallestAiPlugin();
        await sut.ActivateAsync(host);

        var definitions = sut.GetSettingDefinitions();
        Assert.Equal(["api-key", "speechSpeed"], definitions.Select(d => d.Key).ToArray());
        Assert.True(definitions[0].IsSecret);
        Assert.Equal(
            ["0.5", "0.75", "1", "1.25", "1.5", "1.75", "2"],
            definitions[1].Options!.Select(o => o.Value).ToArray());

        Assert.Null(await sut.GetSettingValueAsync("api-key"));
        Assert.Null(await sut.GetSettingValueAsync("unknown"));

        await sut.SetSettingValueAsync("api-key", "smallest-key");

        Assert.Equal("smallest-key", await sut.GetSettingValueAsync("api-key"));
        Assert.True(sut.IsConfigured);
        Assert.Equal("smallest-key", host.Secrets["api-key"]);

        Assert.Equal("1", await sut.GetSettingValueAsync("speechSpeed"));
        await sut.SetSettingValueAsync("speechSpeed", "1.25");
        await sut.SetSettingValueAsync("speechSpeed", "3");
        await sut.SetSettingValueAsync("speechSpeed", "fast");
        Assert.Equal("1.25", await sut.GetSettingValueAsync("speechSpeed"));
        Assert.Equal(1.25, host.GetSetting<double?>("speechSpeed"));
    }

    [Fact]
    public async Task SettingsProvider_ValidateAsyncReportsMissingAndValidApiKey()
    {
        var handler = new CapturingHandler((_, _) =>
            JsonResponse("""{ "error": "probe" }""", HttpStatusCode.BadRequest));
        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices();
        var sut = new SmallestAiPlugin(httpClient);
        await sut.ActivateAsync(host);

        var missing = await sut.ValidateAsync();
        Assert.NotNull(missing);
        Assert.False(missing.IsSuccess);

        await sut.SetSettingValueAsync("api-key", "smallest-key");

        // The probe accepts the key; the voice refresh fails, so the default catalog stays.
        var valid = await sut.ValidateAsync();
        Assert.NotNull(valid);
        Assert.True(valid.IsSuccess);
        Assert.StartsWith("Settings.ApiKeyValidVoicesKept", valid.Message);
        Assert.Single(sut.AvailableVoices);
    }

    [Fact]
    public async Task ValidateApiKeyAsync_TreatsUnauthorizedAsInvalidAndBadAudioAsAuthenticated()
    {
        var seenStatuses = new Queue<HttpStatusCode>(
            [HttpStatusCode.BadRequest, HttpStatusCode.Unauthorized, HttpStatusCode.InternalServerError]);
        var handler = new CapturingHandler((request, body) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://api.smallest.ai/waves/v1/pulse/get_text", request.RequestUri?.GetLeftPart(UriPartial.Path));
            Assert.Equal("Bearer probe-key", request.Headers.Authorization?.ToString());
            Assert.Equal("audio/wav", request.Content?.Headers.ContentType?.MediaType);
            Assert.NotNull(body);

            return JsonResponse("""{ "error": "probe" }""", seenStatuses.Dequeue());
        });

        using var httpClient = new HttpClient(handler);
        var sut = new SmallestAiPlugin(httpClient);

        Assert.True(await sut.ValidateApiKeyAsync("probe-key"));
        Assert.False(await sut.ValidateApiKeyAsync("probe-key"));
        Assert.Null(await sut.ValidateApiKeyAsync("probe-key"));
    }

    [Fact]
    public async Task TranscribeAsync_PostsWavToPulseWithLanguageAndTimestampFlags()
    {
        var handler = new CapturingHandler((request, body) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://api.smallest.ai/waves/v1/pulse/get_text", request.RequestUri?.GetLeftPart(UriPartial.Path));
            Assert.Contains("language=de", request.RequestUri?.Query);
            Assert.Contains("word_timestamps=true", request.RequestUri?.Query);
            Assert.Equal("Bearer smallest-key", request.Headers.Authorization?.ToString());
            Assert.Equal("audio/wav", request.Content?.Headers.ContentType?.MediaType);
            Assert.Equal([1, 2, 3], body);

            return JsonResponse("""
                {
                  "status": "success",
                  "transcription": "Hallo Welt",
                  "language": "de",
                  "words": [
                    { "word": "Hallo", "start": 0.0, "end": 0.5, "confidence": 0.98 },
                    { "word": "Welt", "start": 0.5, "end": 1.1, "confidence": 0.97 }
                  ],
                  "utterances": [
                    { "text": "Hallo Welt", "start": 0.0, "end": 1.1 }
                  ]
                }
                """);
        });

        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "smallest-key" } };
        using var httpClient = new HttpClient(handler);
        var sut = new SmallestAiPlugin(httpClient);
        await sut.ActivateAsync(host);

        var result = await sut.TranscribeAsync([1, 2, 3], "de", translate: false, prompt: null, CancellationToken.None);

        Assert.Equal("Hallo Welt", result.Text);
        Assert.Equal("de", result.DetectedLanguage);
        Assert.Equal(1.1, result.DurationSeconds);
        var segment = Assert.Single(result.Segments);
        Assert.Equal("Hallo Welt", segment.Text);
        Assert.Equal(0.0, segment.Start);
        Assert.Equal(1.1, segment.End);
    }

    [Fact]
    public async Task TranscribeAsync_RequestsAutoDetectionWhenUnspecified()
    {
        var handler = new CapturingHandler((request, _) =>
        {
            Assert.Contains("language=auto", request.RequestUri?.Query);
            return JsonResponse("""{ "status": "success", "transcription": "Hello", "detected_language": "en" }""");
        });

        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "smallest-key" } };
        using var httpClient = new HttpClient(handler);
        var sut = new SmallestAiPlugin(httpClient);
        await sut.ActivateAsync(host);

        var result = await sut.TranscribeAsync([1, 2, 3], null, translate: false, prompt: null, CancellationToken.None);

        Assert.Equal("Hello", result.Text);
        Assert.Equal("en", result.DetectedLanguage);
    }

    [Fact]
    public async Task TranscribeAsync_RejectsTranslation()
    {
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "smallest-key" } };
        var sut = new SmallestAiPlugin();
        await sut.ActivateAsync(host);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.TranscribeAsync([1, 2, 3], "en", translate: true, prompt: null, CancellationToken.None));

        Assert.Contains("does not support translation", ex.Message);
    }

    [Fact]
    public void ParseTranscriptionResponse_FallsBackToWordSegmentsWhenUtterancesAreMissing()
    {
        var result = SmallestAiPlugin.ParseTranscriptionResponse("""
            {
              "status": "success",
              "transcription": "Hello world",
              "words": [
                { "word": "Hello", "start": 0.25, "end": 0.75 },
                { "word": "world", "start": 0.75, "end": 1.25 }
              ]
            }
            """, "en");

        Assert.Equal("Hello world", result.Text);
        Assert.Equal("en", result.DetectedLanguage);
        Assert.Equal(1.25, result.DurationSeconds);
        Assert.Equal(["Hello", "world"], result.Segments.Select(s => s.Text).ToArray());
    }

    [Fact]
    public void StreamingSession_BuildsExpectedUriHeadersAndCollectsTranscriptEvents()
    {
        var uri = SmallestAiStreamingSession.BuildStreamingUri("de", wordTimestamps: true);
        Assert.Equal("wss", uri.Scheme);
        Assert.Equal("api.smallest.ai", uri.Host);
        Assert.Equal("/waves/v1/pulse/get_text", uri.AbsolutePath);
        Assert.Contains("language=de", uri.Query);
        Assert.Contains("encoding=linear16", uri.Query);
        Assert.Contains("sample_rate=16000", uri.Query);
        Assert.Contains("word_timestamps=true", uri.Query);

        var autoUri = SmallestAiStreamingSession.BuildStreamingUri(null, wordTimestamps: true);
        Assert.DoesNotContain("language=", autoUri.Query);

        var headers = SmallestAiStreamingSession.CreateStreamingHeaders("smallest-key");
        Assert.Equal("Bearer smallest-key", headers["Authorization"]);

        var collector = new SmallestAiTranscriptCollector();
        var partial = collector.ApplyEvent("""
            { "type": "transcription", "status": "success", "transcript": "Hel", "is_final": false, "is_last": false }
            """);
        Assert.Equal("Hel", partial?.Text);
        Assert.False(partial?.IsFinal);

        var final = collector.ApplyEvent("""
            { "type": "transcription", "status": "success", "transcript": "Hello", "is_final": true, "is_last": false, "language": "en" }
            """);
        Assert.Equal("Hello", final?.Text);
        Assert.True(final?.IsFinal);

        var last = collector.ApplyEvent("""
            { "type": "transcription", "status": "success", "transcript": "world", "is_final": true, "is_last": true, "language": "en" }
            """);
        Assert.Equal("world", last?.Text);
        Assert.True(last?.IsFinal);
        Assert.Equal("en", collector.DetectedLanguage);
    }

    [Fact]
    public void StreamingCollector_RecordsTerminalSignalForEmptyFinalMessage()
    {
        var collector = new SmallestAiTranscriptCollector();

        var terminal = collector.ApplyEvent("""
            { "type": "transcription", "status": "success", "transcript": "", "is_final": true, "is_last": true }
            """);

        Assert.Null(terminal);
        Assert.True(collector.IsLastReceived);
    }

    [Fact]
    public void StreamingCollector_ThrowsActionableMessageForApiErrors()
    {
        var collector = new SmallestAiTranscriptCollector();

        var ex = Assert.Throws<InvalidOperationException>(() =>
            collector.ApplyEvent("""{ "type": "error", "status": "error", "message": "Invalid API key" }"""));

        Assert.Contains("Invalid API key", ex.Message);
    }

    // Both sets as documented at https://docs.smallest.ai/models/supported-languages
    private static readonly string[] s_documentedRecordingLanguages =
    [
        "en", "hi", "de", "es", "ru", "it", "fr", "nl", "pt", "bg", "cs", "da", "et", "fi", "hu", "lv", "lt",
        "mt", "pl", "ro", "sk", "sv", "uk", "zh", "ja", "ko", "bn", "gu", "kn", "ml", "mr", "or", "ta", "te",
    ];

    private static readonly string[] s_documentedLiveLanguages =
    [
        "en", "hi", "bn", "gu", "mr", "or", "nl", "fr", "de", "it", "pt", "ru", "es", "kn", "ml", "ta", "te",
        "zh", "yue", "ja", "ko",
    ];

    [Fact]
    public void SupportedLanguages_AreTheDocumentedRecordingLanguagesPlusLiveOnlyCantonese()
    {
        using var sut = new SmallestAiPlugin();

        Assert.Equal(
            s_documentedRecordingLanguages.Append("yue").Order(StringComparer.Ordinal),
            sut.SupportedLanguages.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task LiveText_ConnectsForExactlyTheDocumentedLiveLanguages()
    {
        var connected = new List<string>();
        foreach (var language in s_documentedRecordingLanguages.Union(s_documentedLiveLanguages))
        {
            var transport = new ScriptedWebSocketTransport();
            using var sut = await CreateOfflineAsync([], transport);
            try
            {
                await using var session = await sut.StartStreamingAsync(language, CancellationToken.None);
            }
            catch (NotSupportedException)
            {
                // Refused; ConnectionOptions shows whether it connected first.
            }

            if (transport.ConnectionOptions is not null)
                connected.Add(language);
        }

        Assert.Equal(
            s_documentedLiveLanguages.Order(StringComparer.Ordinal),
            connected.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("pl", "pl")]
    [InlineData("kn", "kn")]
    [InlineData("de-DE", "de")]
    [InlineData(null, "auto")]
    public async Task Recording_ChosenInTheApp_SendsTheLanguage(string? chosen, string sent)
    {
        var queries = new List<string>();
        using var sut = await CreateOfflineAsync(queries, new ScriptedWebSocketTransport());

        await sut.TranscribeAsync([1, 2, 3], Select(chosen), [], false, null, CancellationToken.None);

        Assert.Equal([$"?language={sent}&word_timestamps=true"], queries);
    }

    [Theory]
    [InlineData("de-DE", "de")]
    [InlineData("yue", "yue")]
    [InlineData(null, null)]
    public async Task LiveText_ChosenInTheApp_SendsTheLanguage(string? chosen, string? sent)
    {
        var transport = new ScriptedWebSocketTransport();
        using var sut = await CreateOfflineAsync([], transport);

        await using var session = await sut.StartStreamingAsync(Select(chosen), [], null, CancellationToken.None);

        Assert.Equal(sent, HttpUtility.ParseQueryString(transport.ConnectionOptions!.Uri.Query)["language"]);
    }

    [Theory]
    [InlineData("ar")]
    [InlineData("ka")]
    [InlineData("pa")]
    public async Task UnsupportedLanguage_IsRefusedByNameWithNothingSent(string language)
    {
        var queries = new List<string>();
        var transport = new ScriptedWebSocketTransport();
        using var sut = await CreateOfflineAsync(queries, transport);

        var recording = await Assert.ThrowsAsync<TranscriptionLanguageNotSupportedException>(() =>
            sut.TranscribeAsync([1, 2, 3], Select(language), [], false, null, CancellationToken.None));
        await Assert.ThrowsAsync<TranscriptionLanguageNotSupportedException>(() =>
            sut.StartStreamingAsync(Select(language), [], null, CancellationToken.None));

        Assert.Contains($"'{language}'", recording.Message);
        Assert.Empty(queries);
        Assert.Null(transport.ConnectionOptions);
    }

    [Fact]
    public async Task LiveText_ForARecordingOnlyLanguage_FaultsWithoutConnectingAndTheRecordingStillWorks()
    {
        var queries = new List<string>();
        var transport = new ScriptedWebSocketTransport();
        using var sut = await CreateOfflineAsync(queries, transport);
        Exception? fault = null;
        await using var coordinator = new StreamingTranscriptionCoordinator(
            sut, Select("pl"), [], 1, (_, _) => { }, ex => fault = ex);

        await coordinator.StartAsync(CancellationToken.None);

        // A faulted live session is what makes the app transcribe the recording.
        Assert.True(coordinator.Faulted);
        Assert.IsType<NotSupportedException>(fault);
        Assert.Null(transport.ConnectionOptions);

        var result = await sut.TranscribeAsync([1, 2, 3], Select("pl"), [], false, null, CancellationToken.None);

        Assert.Equal("text", result.Text);
        Assert.Equal(["?language=pl&word_timestamps=true"], queries);
    }

    private static LanguageSelection Select(string? language) =>
        language is null ? LanguageSelection.Automatic : LanguageSelection.Explicit(language);

    private static async Task<SmallestAiPlugin> CreateOfflineAsync(
        List<string> queries, ScriptedWebSocketTransport transport)
    {
        var handler = new CapturingHandler((request, _) =>
        {
            queries.Add(request.RequestUri!.Query);
            return JsonResponse("""{ "status": "success", "transcription": "text" }""");
        });
        var sut = new SmallestAiPlugin(
            new HttpClient(handler),
            transportFactory: new ScriptedWebSocketTransportFactory(transport));
        await sut.ActivateAsync(new TestPluginHostServices { Secrets = { ["api-key"] = "smallest-key" } });
        return sut;
    }

    private static JsonElement LoadManifest()
    {
        var basePath = Path.GetFullPath(AppContext.BaseDirectory);
        var relativeManifestPath = Path.Join(
            "..", "..", "..", "..", "..",
            "plugins", "TypeWhisper.Plugin.SmallestAi", "manifest.json");
        var manifestPath = Path.GetFullPath(relativeManifestPath, basePath);
        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        return doc.RootElement.Clone();
    }

    private static JsonElement LoadLocalization(string language)
    {
        var basePath = Path.GetFullPath(AppContext.BaseDirectory);
        var relativeLocalizationPath = Path.Join(
            "..", "..", "..", "..", "..",
            "plugins", "TypeWhisper.Plugin.SmallestAi", "Localization", $"{language}.json");
        var localizationPath = Path.GetFullPath(relativeLocalizationPath, basePath);
        using var doc = JsonDocument.Parse(File.ReadAllText(localizationPath));
        return doc.RootElement.Clone();
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode statusCode = HttpStatusCode.OK) =>
        new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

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

    private sealed class TestPluginHostServices : IPluginHostServices
    {
        private static readonly JsonSerializerOptions s_jsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
        };

        private readonly Dictionary<string, JsonElement> _settings = [];
        private readonly Lock _secretLock = new();
        private int _activeSecretWrites;
        private int _maxConcurrentSecretWrites;
        public Dictionary<string, string?> Secrets { get; } = [];
        public TimeSpan SecretWriteDelay { get; init; }
        public int MaxConcurrentSecretWrites => Volatile.Read(ref _maxConcurrentSecretWrites);
        public int NotifyCapabilitiesChangedCount { get; private set; }

        public Task StoreSecretAsync(string key, string value) =>
            TrackSecretWriteAsync(() => Secrets[key] = value);

        public Task<string?> LoadSecretAsync(string key)
        {
            lock (_secretLock)
                return Task.FromResult(Secrets.GetValueOrDefault(key));
        }

        public Task DeleteSecretAsync(string key) =>
            TrackSecretWriteAsync(() => Secrets.Remove(key));

        private async Task TrackSecretWriteAsync(Action write)
        {
            var active = Interlocked.Increment(ref _activeSecretWrites);
            RecordMaxConcurrentSecretWrites(active);

            try
            {
                if (SecretWriteDelay > TimeSpan.Zero)
                    await Task.Delay(SecretWriteDelay);

                lock (_secretLock)
                    write();
            }
            finally
            {
                Interlocked.Decrement(ref _activeSecretWrites);
            }
        }

        private void RecordMaxConcurrentSecretWrites(int active)
        {
            int current;
            do
            {
                current = Volatile.Read(ref _maxConcurrentSecretWrites);
                if (active <= current)
                    return;
            } while (Interlocked.CompareExchange(ref _maxConcurrentSecretWrites, active, current) != current);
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
        public IPluginPcmPlaybackService PcmPlayback { get; init; } = UnavailablePluginPcmPlaybackService.Instance;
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
