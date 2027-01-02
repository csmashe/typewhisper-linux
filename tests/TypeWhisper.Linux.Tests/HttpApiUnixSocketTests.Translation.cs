// ReSharper disable ArrangeObjectCreationWhenTypeNotEvident -- the request bodies read as plain JSON objects
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Moq;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.PluginSDK.Processes;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.Linux.Tests;

/// <summary>What <c>target_language</c> answers when the language is unknown or the translation fails.</summary>
public sealed partial class HttpApiUnixSocketTests
{
    private const string TranslatedSegments = """[{"id":0,"text":"Good day"},{"id":1,"text":"everyone"}]""";

    [Theory]
    [CombinatorialFormats(null, "")]
    public async Task UnknownSpokenLanguageIsRefused(string format, string? reported)
    {
        using var scenario = new TranslationScenario { Reported = reported };

        using var answer = await scenario.PostAsync(new() { ["response_format"] = format });

        AssertUnknownLanguage(answer);
        Assert.Empty(scenario.Llm.Requests);
    }

    [Theory]
    // settings, request language, request hints, engine reports, expected source (null = refused)
    [InlineData("de", null, null, null, "de")]
    [InlineData("de", null, null, " ", "de")]
    [InlineData("de", null, null, "fr", "fr")]
    [InlineData("de,en", null, null, null, null)]
    [InlineData("de,en", null, null, "", null)]
    [InlineData("de,en", null, null, "de", "de")]
    [InlineData("de,en", "de", null, null, "de")]
    [InlineData("de,de-AT", null, null, null, "de")]
    [InlineData("de,xx", null, null, null, "de")]
    [InlineData("de", "auto", null, null, null)]
    [InlineData("", "de", null, null, "de")]
    [InlineData("", "de", "de,en", null, "de")]
    [InlineData("", null, "de", null, null)]
    [InlineData("", null, "de,en", null, null)]
    [InlineData("de", null, "en", null, null)]
    [InlineData("", null, null, "auto", null)]
    public async Task SpokenLanguageComesFromTheEngineTheRequestOrOneSetting(
        string saved, string? language, string? hints, string? reported, string? expected)
    {
        foreach (var supportsHints in new[] { true, false })
        {
            using var scenario = new TranslationScenario(saved.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                Reported = reported, Engine = { SupportsLanguageHints = supportsHints, SupportedLanguages = ["de", "en", "fr"] },
            };

            using var answer = await scenario.PostAsync(new()
            {
                ["language"] = language, ["language_hints"] = hints?.Split(','), ["target_language"] = "es",
            });

            if (expected is null)
            {
                AssertUnknownLanguage(answer);
                Assert.Empty(scenario.Llm.Requests);
                continue;
            }

            Assert.Equal(HttpStatusCode.OK, answer.Status);
            Assert.StartsWith($"Translate from {expected} to es:", Assert.Single(scenario.Llm.Requests));
        }
    }

    [Fact]
    public async Task SpokenLanguageThatIsTheTargetNeedsNoTranslation()
    {
        using var scenario = new TranslationScenario("de");

        using var answer = await scenario.PostAsync(new() { ["target_language"] = "de-DE" });

        Assert.Equal(HttpStatusCode.OK, answer.Status);
        Assert.Equal("Guten Tag zusammen", answer.Text("text"));
        Assert.Empty(scenario.Llm.Requests);
    }

    [Fact]
    public async Task TranslatingEngineNeedsNoSpokenLanguage()
    {
        using var scenario = new TranslationScenario { Engine = { SupportsTranslation = true } };

        using var answer = await scenario.PostAsync(new() { ["task"] = "translate", ["target_language"] = "es" });

        Assert.Equal(HttpStatusCode.OK, answer.Status);
        Assert.StartsWith("Translate from en to es:", Assert.Single(scenario.Llm.Requests));
    }

    [Theory]
    [InlineData(null, "Guten Tag zusammen")]
    [InlineData("en", "")]
    public async Task UnknownLanguageIsNoErrorWithNothingToTranslate(string? target, string spoken)
    {
        using var scenario = new TranslationScenario { Engine = { Text = spoken } };

        using var answer = await scenario.PostAsync(new() { ["target_language"] = target });

        Assert.Equal(HttpStatusCode.OK, answer.Status);
        Assert.Equal(spoken, answer.Text("text"));
    }

    [Theory]
    // No AI provider: only local models could translate.
    [InlineData(null, null, "ja", "translate", HttpStatusCode.NotImplemented, "translation_unsupported_language")]
    [InlineData("plugin:gone:m", null, "en", null, HttpStatusCode.ServiceUnavailable, "provider_not_configured")]
    [InlineData("plugin:stub:retired", "de", "en", null, HttpStatusCode.ServiceUnavailable, "provider_not_configured")]
    [InlineData("plugin:gone:m", null, "de", "translate", HttpStatusCode.ServiceUnavailable, "provider_not_configured")]
    public async Task CertainFailureIsReportedBeforeTheUpload(
        string? defaultLlm, string? language, string target, string? task, HttpStatusCode status, string reason)
    {
        using var scenario = new TranslationScenario("de")
        {
            Engine = { SupportsTranslation = true }, DefaultLlm = defaultLlm, Reported = "de",
        };

        using var answer = await scenario.PostAsync(new()
        {
            ["language"] = language, ["target_language"] = target, ["task"] = task,
        });

        AssertFailure(answer, status, reason);
        Assert.Equal(0, scenario.Engine.Calls);
    }

    [Theory]
    [InlineData("de", null)]
    [InlineData("", "de")]
    public async Task BrokenDefaultLlmDoesNotStopSpeechInTheTargetLanguage(string saved, string? language)
    {
        using var scenario = new TranslationScenario(saved.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            DefaultLlm = "plugin:gone:m",
        };

        using var answer = await scenario.PostAsync(new() { ["language"] = language, ["target_language"] = "de" });

        Assert.Equal(HttpStatusCode.OK, answer.Status);
        Assert.Equal(1, scenario.Engine.Calls);
    }

    [Theory]
    // settings, request language, request hints
    [InlineData("de", null, "en")]
    [InlineData("en", null, "en,de")]
    [InlineData("en", "en", "de")]
    [InlineData("en,de", null, null)]
    [InlineData("en", "auto", null)]
    [InlineData("", null, null)]
    public async Task BrokenDefaultLlmOnlyCountsOnceTheEngineReportsAnotherLanguage(
        string saved, string? language, string? hints)
    {
        foreach (var reported in new[] { "de", "en" })
        {
            using var scenario = new TranslationScenario(saved.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                DefaultLlm = "plugin:gone:m", Reported = reported,
            };

            using var answer = await scenario.PostAsync(new()
            {
                ["language"] = language, ["language_hints"] = hints?.Split(','), ["target_language"] = "de",
            });

            Assert.Equal(1, scenario.Engine.Calls);
            if (reported == "en")
            {
                AssertFailure(answer, HttpStatusCode.ServiceUnavailable, "provider_not_configured");
                continue;
            }

            Assert.Equal(HttpStatusCode.OK, answer.Status);
            Assert.Equal("Guten Tag zusammen", answer.Text("text"));
        }
    }

    [Theory]
    [InlineData("test", 0)]
    [InlineData("other", 1)]
    public async Task BrokenDefaultLlmIsOnlyReportedEarlyForTheSelectedModel(string model, int calls)
    {
        using var scenario = new TranslationScenario("en") { DefaultLlm = "plugin:gone:m", Reported = "de" };

        using var answer = await scenario.PostAsync(new()
        {
            ["model"] = $"plugin:test-speech:{model}", ["target_language"] = "de",
        });

        Assert.Equal(calls == 0 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK, answer.Status);
        Assert.Equal(calls, scenario.Engine.Calls);
    }

    [Fact]
    public async Task HintsWithoutTheTargetLeaveABrokenDefaultLlmCertainToFail()
    {
        using var scenario = new TranslationScenario("de") { DefaultLlm = "plugin:gone:m" };

        using var answer = await scenario.PostAsync(new() { ["language_hints"] = new List<string> { "en" }, ["target_language"] = "fr" });

        AssertFailure(answer, HttpStatusCode.ServiceUnavailable, "provider_not_configured");
        Assert.Equal(0, scenario.Engine.Calls);
    }

    [Fact]
    public async Task ChosenLanguageDoesNotStopSpeechTheEngineReportsInTheTarget()
    {
        using var scenario = new TranslationScenario { DefaultLlm = null, Reported = "ja" };

        using var answer = await scenario.PostAsync(new() { ["language"] = "de", ["target_language"] = "ja" });

        Assert.Equal(HttpStatusCode.OK, answer.Status);
        Assert.Equal("Guten Tag zusammen", answer.Text("text"));
    }

    [Theory]
    [InlineData("ca", "es")]
    [InlineData("yue", "zh")]
    [InlineData("uk", "ru")]
    public async Task ChosenLanguageWithoutAModelIsNoErrorWhenTheEngineReportsAnother(string language, string reported)
    {
        using var scenario = new TranslationScenario { DefaultLlm = null, Reported = reported };

        using var answer = await scenario.PostAsync(new() { ["language"] = language });

        // Reaching for the reported language's model shows that the pair was accepted.
        AssertFailure(answer, HttpStatusCode.ServiceUnavailable, "model_download_failed");
        Assert.Equal(1, scenario.Engine.Calls);
    }

    [Theory]
    [InlineData("qaa", "en")]
    [InlineData("de", "ja")]
    public async Task LanguageReportedAfterTheUploadCanBeUnsupportedToo(string reported, string target)
    {
        using var scenario = new TranslationScenario { DefaultLlm = null, Reported = reported };

        using var answer = await scenario.PostAsync(new() { ["target_language"] = target });

        AssertFailure(answer, HttpStatusCode.NotImplemented, "translation_unsupported_language");
    }

    public static TheoryData<Exception, HttpStatusCode, string> AiFailures => new()
    {
        { Failure(PluginRequestFailureKind.Network), HttpStatusCode.ServiceUnavailable, "provider_unavailable" },
        { Failure(PluginRequestFailureKind.ServerError, 500), HttpStatusCode.ServiceUnavailable, "provider_unavailable" },
        { Failure(PluginRequestFailureKind.Timeout), HttpStatusCode.ServiceUnavailable, "provider_unavailable" },
        { Failure(PluginRequestFailureKind.Authentication, 401), HttpStatusCode.BadGateway, "provider_authentication_failed" },
        { Failure(PluginRequestFailureKind.Permission, 403), HttpStatusCode.BadGateway, "provider_authentication_failed" },
        { Failure(PluginRequestFailureKind.InvalidRequest, 402), HttpStatusCode.BadGateway, "provider_rejected_request" },
        { Failure(PluginRequestFailureKind.RequestTooLarge, 413), HttpStatusCode.BadGateway, "provider_rejected_request" },
        { Failure(PluginRequestFailureKind.RateLimit, 429), HttpStatusCode.ServiceUnavailable, "provider_rate_limited" },
        { Failure(PluginRequestFailureKind.OutputTruncated), HttpStatusCode.BadGateway, "provider_failed" },
        { Failure(PluginRequestFailureKind.OutputIncomplete), HttpStatusCode.BadGateway, "provider_failed" },
        { Failure(PluginRequestFailureKind.EmptyResponse), HttpStatusCode.BadGateway, "provider_failed" },
        { Failure(PluginRequestFailureKind.Configuration), HttpStatusCode.ServiceUnavailable, "provider_not_configured" },
        { new TimeoutException("raw"), HttpStatusCode.ServiceUnavailable, "provider_unavailable" },
        { new TaskCanceledException("raw", new TimeoutException()), HttpStatusCode.ServiceUnavailable, "provider_unavailable" },
        { new HttpRequestException("raw"), HttpStatusCode.ServiceUnavailable, "provider_unavailable" },
        { new HttpRequestException("raw", null, HttpStatusCode.Unauthorized), HttpStatusCode.BadGateway, "provider_authentication_failed" },
        { new HttpRequestException("raw", null, HttpStatusCode.Forbidden), HttpStatusCode.BadGateway, "provider_authentication_failed" },
        { new JsonException("raw"), HttpStatusCode.BadGateway, "provider_failed" },
        { new InvalidOperationException("raw"), HttpStatusCode.BadGateway, "provider_failed" },
    };

    [Theory]
    [InlineData("json")]
    [InlineData("srt")]
    public async Task UnreadableAnswerIsNotQuotedInTheErrorOrTheLog(string format)
    {
        var log = new StringWriter();
        using var listener = new System.Diagnostics.TextWriterTraceListener(TextWriter.Synchronized(log));
        using var scenario = new TranslationScenario
        {
            Reported = "de", Llm = { Answer = _ => throw new InvalidOperationException("Body: sk-secret-4711 Guten Tag") },
        };
        System.Diagnostics.Trace.Listeners.Add(listener);
        try
        {
            using var answer = await scenario.PostAsync(new() { ["response_format"] = format });

            AssertFailure(answer, HttpStatusCode.BadGateway, "provider_failed");
            Assert.Equal("Stub AI returned an unreadable answer.", answer.Text("error"));
        }
        finally
        {
            System.Diagnostics.Trace.Listeners.Remove(listener);
        }

        Assert.Contains("Translation failed: Unknown", log.ToString());
        Assert.DoesNotContain("sk-secret-4711", log.ToString());
    }

    [Theory]
    [MemberData(nameof(AiFailures))]
    public async Task AiFailureAnswersLikeASpeechFailure(Exception failure, HttpStatusCode status, string reason)
    {
        foreach (var format in new[] { "json", "srt" })
        {
            using var scenario = new TranslationScenario { Reported = "de", Llm = { Answer = _ => throw failure } };

            using var answer = await scenario.PostAsync(new() { ["response_format"] = format });

            AssertFailure(answer, status, reason);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetryAfterIsPassedOnAndReadableForBrowsers(bool speech)
    {
        var busy = new PluginRequestException(
            "busy", PluginRequestFailureKind.RateLimit, 429, retryAfter: TimeSpan.FromSeconds(119.2));
        using var scenario = new TranslationScenario { Reported = "de", Llm = { Answer = _ => throw busy } };
        scenario.Engine.Failure = speech ? busy : null;

        using var answer = await scenario.PostAsync([], fromBrowser: true);

        AssertFailure(answer, HttpStatusCode.ServiceUnavailable, "provider_rate_limited");
        Assert.Equal("120", Assert.Single(answer.Response.Headers.GetValues("Retry-After")));
        Assert.Contains("Retry-After", Assert.Single(answer.Response.Headers.GetValues("Access-Control-Expose-Headers")));
    }

    [Fact]
    public async Task RetryAfterIsLeftOutWhenTheProviderSentNone()
    {
        using var scenario = new TranslationScenario
        {
            Reported = "de", Llm = { Answer = _ => throw Failure(PluginRequestFailureKind.Authentication, 401, null) },
        };

        using var answer = await scenario.PostAsync([]);

        Assert.False(answer.Response.Headers.Contains("Retry-After"));
    }

    public static TheoryData<Exception?, string> DownloadFailures => new()
    {
        { null, "HTTP 404" },
        { new HttpRequestException(HttpRequestError.ConnectionError, "refused", new SocketException(111)), "connection" },
        { new TaskCanceledException("timeout", new TimeoutException()), "stopped responding" },
        { new IOException("No space left on device", 28), "disk space" },
        { new UnauthorizedAccessException("/private/path"), "not writable" },
    };

    [Theory]
    [InlineData("<html>login</html>")]
    [InlineData("<html>login</html>", "utf-16")]
    [InlineData("<html>login</html>", "utf-16BE")]
    [InlineData("\uFEFF\n <!doctype html>")]
    [InlineData("")]
    public async Task AnswerThatIsNoModelIsRefusedAndNotKept(string body, string encoding = "utf-8")
    {
        using var scenario = new TranslationScenario { DefaultLlm = null, Reported = "de" };
        var downloads = 0;
        scenario.Download = () =>
        {
            downloads++;
            var charset = Encoding.GetEncoding(encoding);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(encoding == "utf-8"
                    ? charset.GetBytes(body)
                    : [.. charset.GetPreamble(), .. charset.GetBytes(body)]),
            };
        };

        for (var request = 1; request <= 2; request++)
        {
            using var answer = await scenario.PostAsync([]);

            AssertFailure(answer, HttpStatusCode.ServiceUnavailable, "model_download_failed");
            Assert.Equal(request, downloads);
            Assert.Empty(scenario.ModelFiles);
        }
    }

    [Fact]
    public async Task LoginPageSavedEarlierIsDownloadedAgain()
    {
        using var scenario = new TranslationScenario { DefaultLlm = null, Reported = "de" };
        var model = TranslationModelInfo.FindModel("de", "en")!;
        foreach (var file in model.Files)
            scenario.SaveModelFile(Path.Join(model.SubDirectory, file.FileName), "<html>login</html>");
        scenario.Download = () => new HttpResponseMessage(HttpStatusCode.NotFound);

        using var answer = await scenario.PostAsync([]);

        AssertFailure(answer, HttpStatusCode.ServiceUnavailable, "model_download_failed");
        Assert.Contains("HTTP 404", answer.Text("error"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnusableModelFolderIsAFailedDownload(bool exists)
    {
        using var scenario = new TranslationScenario { DefaultLlm = null, Reported = "de" };
        using var blocked = scenario.BlockModelFolder(exists);

        using var answer = await scenario.PostAsync([]);

        AssertFailure(answer, HttpStatusCode.ServiceUnavailable, "model_download_failed");
        Assert.Contains("missing or not writable", answer.Text("error"));
    }

    [Theory]
    [MemberData(nameof(DownloadFailures))]
    public async Task FailedTranslationModelDownloadIsReportedLikeASpeechModel(Exception? failure, string text)
    {
        using var scenario = new TranslationScenario { DefaultLlm = null, Reported = "de" };
        scenario.Download = () => failure is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : throw failure;

        using var answer = await scenario.PostAsync([]);

        AssertFailure(answer, HttpStatusCode.ServiceUnavailable, "model_download_failed");
        Assert.Contains(text, answer.Text("error"));
    }

    [Theory]
    [CombinatorialFormats("", "  ", "\"\"", "\u200B", "\uFEFF")]
    public async Task EmptyTranslationIsAnError(string format, string reply)
    {
        // The segments of verbose_json are translated well; only the full text is empty.
        using var scenario = new TranslationScenario
        {
            Reported = "de",
            Llm = { Answer = text => format == "verbose_json" && text.StartsWith('[') ? TranslatedSegments : reply },
        };

        using var answer = await scenario.PostAsync(new() { ["response_format"] = format });

        AssertFailure(answer, HttpStatusCode.BadGateway, "provider_failed");
        Assert.Contains("empty translation", answer.Text("error"));
        Assert.Single(scenario.Llm.Requests);
    }

    private static PluginRequestException Failure(PluginRequestFailureKind kind, int? status = null) =>
        // A zero wait keeps the retries of transient failures instant.
        Failure(kind, status, TimeSpan.Zero);

    private static PluginRequestException Failure(PluginRequestFailureKind kind, int? status, TimeSpan? retryAfter) =>
        new("The AI service failed.", kind, status, retryAfter);

    private static void AssertUnknownLanguage(ApiAnswer answer)
    {
        AssertFailure(answer, HttpStatusCode.UnprocessableEntity, "source_language_unknown");
        Assert.Equal(
            "The spoken language is unknown, so the text could not be translated. "
            + "Set language, or choose a speech model that reports it.",
            answer.Text("error"));
    }

    private static void AssertFailure(ApiAnswer answer, HttpStatusCode status, string reason)
    {
        Assert.Equal((status, reason), (answer.Status, answer.Text("reason")));
        Assert.False(string.IsNullOrWhiteSpace(answer.Text("error")));
    }

    /// <summary>Every response format with each of the given values.</summary>
    [AttributeUsage(AttributeTargets.Method)]
    private sealed class CombinatorialFormatsAttribute(params string?[] values) : Xunit.Sdk.DataAttribute
    {
        public override IEnumerable<object?[]> GetData(MethodInfo testMethod) =>
            from format in new[] { "text", "json", "verbose_json", "srt", "vtt" }
            from value in values
            select new object?[] { format, value };
    }

    private sealed record ApiAnswer(HttpResponseMessage Response, string Body) : IDisposable
    {
        public HttpStatusCode Status => Response.StatusCode;

        public string? Text(string property)
        {
            using var json = JsonDocument.Parse(Body);
            return json.RootElement.TryGetProperty(property, out var value) ? value.GetString() : null;
        }

        public void Dispose() => Response.Dispose();
    }

    /// <summary>German speech, one AI provider and the real translation service; nothing reaches the network.</summary>
    private sealed class TranslationScenario(params string[] savedLanguages) : IDisposable
    {
        private readonly string _models = TestPaths.CreateTempDirectory("TypeWhisper.HttpApiTranslation");

        public SpeechEngine Engine { get; } = new();
        public AnsweringLlm Llm { get; } = new();
        public string? Reported { init => Engine.Reported = value; }

        /// <summary>Null leaves only the local models.</summary>
        public string? DefaultLlm { get; init; } = "plugin:stub:m";

        public Func<HttpResponseMessage> Download { get; set; } = () => throw new HttpRequestException("no network in tests");

        public IEnumerable<string> ModelFiles => Directory.EnumerateFiles(_models, "*", SearchOption.AllDirectories);

        public void SaveModelFile(string relativePath, string content)
        {
            var path = Path.Join(_models, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        /// <summary>Makes the model folder read-only, or removes it, until disposed.</summary>
        public IDisposable BlockModelFolder(bool keep)
        {
            if (keep)
                File.SetUnixFileMode(_models, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            else
                Directory.Delete(_models);
            return new Unblock(_models);
        }

        private sealed class Unblock(string folder) : IDisposable
        {
            public void Dispose()
            {
                Directory.CreateDirectory(folder);
                File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        public async Task<ApiAnswer> PostAsync(Dictionary<string, object?> payload, bool fromBrowser = false)
        {
            using var plugins = TestPluginManagerFactory.Create(llmProviders: DefaultLlm is null ? [] : [Llm]);
            var settings = TestPluginManagerFactory.CreateSettings(
                new AppSettings { DefaultLlmProvider = DefaultLlm, LocalModelStoragePath = _models }).Object;
            using var translation = new TranslationService(plugins, settings);
            typeof(TranslationService).GetField("_httpClient", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(translation, new HttpClient(new StubHandler(() => Download())));
            var dictionary = new Mock<IDictionaryService>();
            dictionary.Setup(service => service.GetEnabledTerms()).Returns([]);
            dictionary.Setup(service => service.ApplyCorrections(It.IsAny<string>())).Returns((string text) => text);
            dictionary.Setup(service => service.PreviewSegmentCorrections(It.IsAny<IReadOnlyList<string>>()))
                .Returns((IReadOnlyList<string> texts) => texts);
            using var fixture = new ApiFixture(
                transcriptionEngine: Engine,
                dictionary: dictionary.Object,
                pipeline: new PostProcessingPipeline(),
                translation: translation,
                audioProbeResult: new ProcessRunOutcome(
                    ProcessRunStatus.Exited, 0, [0, 1, 2, 3], [], ProcessOutputStatus.Complete, null));
            fixture.Settings.Object.Update(current => current.WithLanguageHints(savedLanguages));
            fixture.Start();
            payload["path"] = fixture.CreateSupportedAudioFile();
            payload.TryAdd("target_language", "en");
            using var client = fixture.CreateTcpClient(withBearer: true, TimeSpan.FromSeconds(30));
            if (fromBrowser)
                client.DefaultRequestHeaders.Add("Origin", $"http://localhost:{fixture.Port}");
            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            var response = await client.PostAsync("/v1/transcribe/local-file", content);
            return new ApiAnswer(response, await response.Content.ReadAsStringAsync());
        }

        public void Dispose() => TestPaths.DeleteDirectory(_models);
    }

    private sealed class StubHandler(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(answer());
    }

    private sealed class AnsweringLlm : ILlmProviderRole
    {
        public Func<string, string> Answer { get; set; } = text => text.StartsWith('[') ? TranslatedSegments : "Good day everyone";
        public List<string> Requests { get; } = [];
        public string PluginId => "stub";
        public string ProviderName => "Stub AI";
        public bool IsAvailable => true;
        public IReadOnlyList<PluginModelInfo> SupportedModels { get; } = [new("m", "M")];

        public Task<string> ProcessAsync(string systemPrompt, string userText, string model, CancellationToken ct)
        {
            Requests.Add(userText);
            return Task.FromResult(Answer(userText));
        }
    }

    private sealed class SpeechEngine : ITranscriptionEngineRole
    {
        public int Calls { get; private set; }
        public string Text { get; set; } = "Guten Tag zusammen";
        public string? Reported { get; set; }
        public Exception? Failure { get; set; }
        public string PluginId => "test-speech";
        public string ProviderId => "test-speech";
        public string ProviderDisplayName => "Test speech";
        public bool IsConfigured => true;
        public IReadOnlyList<PluginModelInfo> TranscriptionModels { get; } = [new("test", "Test"), new("other", "Other")];
        public string SelectedModelId { get; private set; } = "test";
        public bool SupportsTranslation { get; set; }
        public bool SupportsLanguageHints { get; set; } = true;
        public IReadOnlyList<string> SupportedLanguages { get; set; } = [];

        public void SelectModel(string modelId) => SelectedModelId = modelId;

        public Task<PluginTranscriptionResult> TranscribeAsync(
            byte[] wavAudio, string? language, bool translate, string? prompt, CancellationToken ct) => Answer();

        public Task<PluginTranscriptionResult> TranscribeWithLanguageHintsAsync(
            byte[] wavAudio, IReadOnlyList<string> languageHints, bool translate, string? prompt, CancellationToken ct) => Answer();

        private Task<PluginTranscriptionResult> Answer()
        {
            Calls++;
            return Failure is not null
                ? Task.FromException<PluginTranscriptionResult>(Failure)
                : Task.FromResult(new PluginTranscriptionResult(Text, Reported!, 4)
                {
                    Segments = Text.Length == 0 ? [] : [new("Guten Tag", 0.2, 1.3), new("zusammen", 2.1, 3.8)],
                });
        }
    }
}
