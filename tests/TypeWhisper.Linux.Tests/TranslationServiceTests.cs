using System.Net;
using System.Text.Json;
using Moq;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Core.Translation;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class TranslationServiceTests
{
    [Fact]
    public async Task SegmentsUseJsonAndTargetPromptAndRecordProvenance()
    {
        var provider = CreateProvider();
        const string reply = "[{\"id\":0,\"text\":\"Hallo\"},{\"id\":1,\"text\":\"Welt\"}]";
        string? sentPrompt = null;
        string? sentText = null;
        provider.Setup(p => p.ProcessAsync(It.IsAny<string>(), It.IsAny<string>(), "test", It.IsAny<CancellationToken>()))
            .Callback<string, string, string, CancellationToken>((prompt, text, _, _) =>
            {
                sentPrompt = prompt;
                sentText = text;
            })
            .ReturnsAsync(reply);
        using var manager = TestPluginManagerFactory.Create(llmProviders: [provider.Object]);
        using var service = new TranslationService(manager);
        var capture = new LlmCallCapture();

        var result = await service.TranslateSegmentsAsync(["Hello", "World"], "en", "de", capture);

        Assert.Equal(["Hallo", "Welt"], result);
        Assert.Contains("into de.", sentPrompt);
        using var json = JsonDocument.Parse(sentText!);
        var entries = json.RootElement.EnumerateArray().ToList();
        Assert.Equal(2, entries.Count);
        Assert.Equal(0, entries[0].GetProperty("id").GetInt32());
        Assert.Equal("Hello", entries[0].GetProperty("text").GetString());
        Assert.Equal(1, entries[1].GetProperty("id").GetInt32());
        Assert.Equal("World", entries[1].GetProperty("text").GetString());
        var provenance = Assert.Single(capture.Calls);
        Assert.Equal(sentPrompt, provenance.SystemPromptSent);
        Assert.Equal(sentText, provenance.UserPromptSent);
        Assert.Equal(reply, provenance.ResponseReceived);
        Assert.Equal("test", provenance.ModelId);
    }

    [Theory]
    [InlineData("en", false)]
    [InlineData("de", true)]
    public async Task SameLanguageOrEmptyInputReturnsInputWithoutProvider(string target, bool empty)
    {
        var provider = new Mock<ILlmProviderRole>(MockBehavior.Strict);
        using var manager = TestPluginManagerFactory.Create(llmProviders: [provider.Object]);
        using var service = new TranslationService(manager);
        IReadOnlyList<string> texts = empty ? [] : ["Hello", "World"];

        var result = await service.TranslateSegmentsAsync(texts, "en", target);

        Assert.Same(texts, result);
        provider.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("en_us", "en")]
    [InlineData("en", "en-US")]
    [InlineData("en", "EN")]
    [InlineData("cmn-Hans-CN", "zh")]
    public async Task SameLanguageWithAnotherRegionOrCaseReturnsInputWithoutProvider(string source, string target)
    {
        var provider = new Mock<ILlmProviderRole>(MockBehavior.Strict);
        using var manager = TestPluginManagerFactory.Create(llmProviders: [provider.Object]);
        using var service = new TranslationService(manager);
        IReadOnlyList<string> texts = ["Hello", "World"];

        Assert.Equal("Hello", await service.TranslateAsync("Hello", source, target));
        Assert.Same(texts, await service.TranslateSegmentsAsync(texts, source, target));
        provider.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("de_DE", "en-US")]
    [InlineData("fr-FR", "DE")]
    public async Task RegionalTagsUseTheLocalModelsOfTheirBaseLanguages(string source, string target)
    {
        using var manager = TestPluginManagerFactory.Create();
        using var service = new TranslationService(manager);
        // Loading a model observes the canceled token; without a model UnsupportedTranslationException is thrown instead.
        var canceled = new CancellationToken(canceled: true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.TranslateAsync("Hello", source, target, ct: canceled));
    }

    // "qaa" is reserved for private use, so no model will ever cover it.
    [Fact]
    public async Task LanguageWithoutLocalModelIsStillAnErrorNamingTheOriginalTag()
    {
        using var manager = TestPluginManagerFactory.Create();
        using var service = new TranslationService(manager);

        var error = await Assert.ThrowsAsync<UnsupportedTranslationException>(() =>
            service.TranslateAsync("Hello", "qaa_us", "en"));

        Assert.Contains("qaa_us -> en", error.Message);
    }

    [Fact]
    public async Task LlmPromptKeepsTheOriginalTags()
    {
        var provider = CreateProvider();
        provider.Setup(p => p.ProcessAsync(It.IsAny<string>(), It.IsAny<string>(), "test", It.IsAny<CancellationToken>()))
            .ReturnsAsync("Hello");
        using var manager = TestPluginManagerFactory.Create(llmProviders: [provider.Object]);
        using var service = new TranslationService(manager);

        await service.TranslateAsync("Hallo", "de_AT", "en-GB");

        provider.Verify(p => p.ProcessAsync(
            It.IsAny<string>(), It.Is<string>(text => text.StartsWith("Translate from de_AT to en-GB:")),
            "test", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task MismatchingReplySurfacesSegmentMismatch()
    {
        var provider = CreateProvider();
        provider.Setup(p => p.ProcessAsync(It.IsAny<string>(), It.IsAny<string>(), "test", It.IsAny<CancellationToken>()))
            .ReturnsAsync("[]");
        using var manager = TestPluginManagerFactory.Create(llmProviders: [provider.Object]);
        using var service = new TranslationService(manager);

        await Assert.ThrowsAsync<SegmentTranslationMismatchException>(() =>
            service.TranslateSegmentsAsync(["Hello", "World"], "en", "de"));
    }

    [Theory]
    [InlineData(PluginRequestFailureKind.Network, null)]
    [InlineData(PluginRequestFailureKind.Timeout, 408)]
    [InlineData(PluginRequestFailureKind.RateLimit, 429)]
    [InlineData(PluginRequestFailureKind.ServerError, 503)]
    [InlineData(PluginRequestFailureKind.ServerError, 529)]
    public async Task TransientErrorIsRetriedUpToTwice(PluginRequestFailureKind kind, int? status)
    {
        var failure = new PluginRequestException("busy", kind, status);
        using var recovering = new RetryScenario(request => request == 1 ? throw failure : "Hallo");
        var capture = new LlmCallCapture();

        Assert.Equal("Hallo", await recovering.Service.TranslateAsync("Hello", "en", "de", capture));
        Assert.Equal(2, recovering.Requests.Count);
        Assert.Equal("Hallo", Assert.Single(capture.Calls).ResponseReceived);

        using var broken = new RetryScenario(_ => throw failure);
        var error = await Assert.ThrowsAsync<PluginRequestException>(() =>
            broken.Service.TranslateAsync("Hello", "en", "de"));
        Assert.Same(failure, error);
        Assert.Equal(3, broken.Requests.Count);
    }

    [Theory]
    [InlineData(PluginRequestFailureKind.InvalidRequest, 400)]
    [InlineData(PluginRequestFailureKind.Authentication, 401)]
    [InlineData(PluginRequestFailureKind.OutputTruncated, null)]
    [InlineData(PluginRequestFailureKind.Timeout, null)]
    public async Task PermanentErrorAndClientTimeoutAreNotRetried(PluginRequestFailureKind kind, int? status)
    {
        using var scenario = new RetryScenario(_ => throw new PluginRequestException("no", kind, status));

        var text = await Assert.ThrowsAsync<PluginRequestException>(() =>
            scenario.Service.TranslateAsync("Hello", "en", "de"));
        var segments = await Assert.ThrowsAsync<PluginRequestException>(() =>
            scenario.Service.TranslateSegmentsAsync(["Hello"], "en", "de"));

        Assert.Equal(2, scenario.Requests.Count);
        Assert.All([text, segments], error =>
        {
            Assert.Equal(kind, error.FailureKind);
            Assert.False(error.IsTransient);
        });
    }

    [Fact]
    public async Task RetryAfterIsHonouredUnlessItIsTooLong()
    {
        var retryAfter = TimeSpan.FromSeconds(1);
        var sentAt = new List<long>();
        using var scenario = new RetryScenario(request =>
        {
            sentAt.Add(System.Diagnostics.Stopwatch.GetTimestamp());
            return request == 1
                ? throw new PluginRequestException("wait", PluginRequestFailureKind.RateLimit, 429, retryAfter)
                : "Hallo";
        });
        Assert.Equal("Hallo", await scenario.Service.TranslateAsync("Hello", "en", "de"));
        // Without the header, the wait is a quarter of a second.
        Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(sentAt[0], sentAt[1]) > retryAfter * 0.9);

        using var tooLong = new RetryScenario(_ => throw new PluginRequestException(
            "wait", PluginRequestFailureKind.RateLimit, 429, TimeSpan.FromHours(1)));
        await Assert.ThrowsAsync<PluginRequestException>(() => tooLong.Service.TranslateAsync("Hello", "en", "de"));
        Assert.Single(tooLong.Requests);
    }

    [Fact]
    public async Task OnlyTheFailedSegmentBatchIsRepeated()
    {
        // 32 segments fit in a batch.
        var texts = Enumerable.Range(0, 80).Select(id => $"cue {id}").ToList();
        using var scenario = new RetryScenario((request, json) => request == 2
            ? throw new PluginRequestException("overloaded", PluginRequestFailureKind.ServerError, 529)
            : json.Replace("cue", "Satz"));

        var translated = await scenario.Service.TranslateSegmentsAsync(texts, "en", "de");

        Assert.Equal(texts.Select(text => text.Replace("cue", "Satz")), translated);
        Assert.Equal(4, scenario.Requests.Count);
        Assert.Equal(scenario.Requests[1], scenario.Requests[2]);
        Assert.Equal(3, scenario.Requests.Distinct().Count());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationEndsTheWaitBeforeARetry(bool segments)
    {
        using var user = new CancellationTokenSource();
        using var scenario = new RetryScenario(_ => throw new PluginRequestException(
            "wait", PluginRequestFailureKind.RateLimit, 429, TimeSpan.FromSeconds(10)));

        Task translation = segments
            ? scenario.Service.TranslateSegmentsAsync(["Hello"], "en", "de", ct: user.Token)
            : scenario.Service.TranslateAsync("Hello", "en", "de", ct: user.Token);
        Assert.False(translation.IsCompleted);
        await user.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => translation.WaitAsync(TimeSpan.FromSeconds(8), CancellationToken.None));
        Assert.Single(scenario.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationReachesTheRunningRequest(bool segments)
    {
        using var user = new CancellationTokenSource();
        var provider = CreateProvider();
        provider.Setup(p => p.ProcessAsync(It.IsAny<string>(), It.IsAny<string>(), "test", It.IsAny<CancellationToken>()))
            .Returns<string, string, string, CancellationToken>(async (_, _, _, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return "";
            });
        using var manager = TestPluginManagerFactory.Create(llmProviders: [provider.Object]);
        using var service = new TranslationService(manager);

        Task translation = segments
            ? service.TranslateSegmentsAsync(["Hello"], "en", "de", ct: user.Token)
            : service.TranslateAsync("Hello", "en", "de", ct: user.Token);
        await user.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => translation.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None));
    }

    [Fact]
    public async Task SameLanguageTextIsReturnedWithoutARequest()
    {
        using var scenario = new RetryScenario(_ => "unexpected");

        Assert.Equal("Hello", await scenario.Service.TranslateAsync("Hello", "en", "en"));
        Assert.Empty(scenario.Requests);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true, true)]
    public void ModelStoragePrefersCompleteCopiesThenDownloadsToTheConfiguredFolder(
        bool completeDefault, bool completeCustom, bool useDefault, bool emptyFile = false)
    {
        var root = TestPaths.CreateTempDirectory("TypeWhisper.TranslationServiceTests");
        try
        {
            var model = TranslationModelInfo.FindModel("en", "de")!;
            var custom = Directory.CreateDirectory(Path.Join(root, "custom")).FullName;
            var original = Path.Join(root, "original");
            var originalModel = Prepare(original, completeDefault);
            var customModel = Prepare(custom, completeCustom);
            if (emptyFile)
            {
                File.WriteAllText(Path.Join(customModel, model.Files[0].FileName), "");
            }

            using var manager = TestPluginManagerFactory.Create();
            var settings = TestPluginManagerFactory.CreateSettings(
                AppSettings.Default with { LocalModelStoragePath = custom });
            using var service = new TranslationService(manager, settings.Object);

            Assert.Equal(useDefault ? originalModel : customModel, service.ResolveModelDirectory(model, original));

            string Prepare(string folder, bool complete)
            {
                var path = Directory.CreateDirectory(Path.Join(folder, model.SubDirectory)).FullName;
                foreach (var file in model.Files.Skip(complete ? 0 : 1))
                {
                    File.WriteAllText(Path.Join(path, file.FileName), "model data");
                }

                return path;
            }
        }
        finally
        {
            TestPaths.DeleteDirectory(root);
        }
    }

    [Theory]
    [InlineData("en", "ja")]
    [InlineData("de", "ja")]
    [InlineData("en-US", "ja-JP")]
    public async Task JapaneseWithoutLlmProviderAsksForOneAndLoadsNoModel(string source, string target)
    {
        using var manager = TestPluginManagerFactory.Create();
        using var service = new TranslationService(manager);
        // Loading a model would observe the canceled token before downloading anything.
        var canceled = new CancellationToken(canceled: true);

        var text = await Assert.ThrowsAsync<UnsupportedTranslationException>(() =>
            service.TranslateAsync("Thank you.", source, target, ct: canceled));
        var segments = await Assert.ThrowsAsync<UnsupportedTranslationException>(() =>
            service.TranslateSegmentsAsync(["Thank you."], source, target, ct: canceled));

        Assert.Equal(Loc.Instance["Translation.JapaneseNeedsLlm"], text.Message);
        Assert.Equal(text.Message, segments.Message);
    }

    [Fact]
    public async Task JapaneseWithLlmProviderIsTranslated()
    {
        var provider = CreateProvider();
        provider.Setup(p => p.ProcessAsync(It.IsAny<string>(), It.IsAny<string>(), "test", It.IsAny<CancellationToken>()))
            .ReturnsAsync("ありがとうございます。");
        using var manager = TestPluginManagerFactory.Create(llmProviders: [provider.Object]);
        using var service = new TranslationService(manager);

        Assert.Equal("ありがとうございます。", await service.TranslateAsync("Thank you.", "en", "ja"));
    }

    [Theory]
    [InlineData("de", "en", true)]
    [InlineData("de-AT", "es", true)]
    [InlineData("fr", "de", true)]
    [InlineData("qaa", "en", false)]
    [InlineData("qaa", "QAA-x", true)]
    [InlineData("de", "pl", false)]
    [InlineData("de", "ja", false)]
    [InlineData(null, "ja", true)]
    public void OnlyLanguagesWithALocalModelCanBeTranslatedWithoutAnLlm(string? source, string target, bool possible)
    {
        using var manager = TestPluginManagerFactory.Create();
        using var service = new TranslationService(manager);

        var error = Record.Exception(() => service.EnsureCanTranslate(source, target));

        Assert.Equal(possible ? null : typeof(UnsupportedTranslationException), error?.GetType());
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("  \n", false)]
    [InlineData("\"\"", false)]
    [InlineData("", true)]
    [InlineData("  \n", true)]
    public async Task EmptyAnswerIsAnErrorThatIsNotRequestedAgain(string answer, bool segments)
    {
        using var scenario = new RetryScenario(_ => answer);
        var capture = new LlmCallCapture();

        var error = await Assert.ThrowsAsync<PluginRequestException>(async () =>
        {
            if (segments) await scenario.Service.TranslateSegmentsAsync(["Hello"], "en", "de", capture);
            else await scenario.Service.TranslateAsync("Hello", "en", "de", capture);
        });

        Assert.Equal(PluginRequestFailureKind.EmptyResponse, error.FailureKind);
        Assert.Equal(Loc.Instance.GetString("Translation.EmptyAnswer", "Test provider"), error.Message);
        Assert.Single(scenario.Requests);
        Assert.Equal(answer, Assert.Single(capture.Calls).ResponseReceived);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, PluginRequestFailureKind.Authentication)]
    [InlineData(HttpStatusCode.Forbidden, PluginRequestFailureKind.Permission)]
    [InlineData(HttpStatusCode.BadGateway, PluginRequestFailureKind.Network)]
    [InlineData(null, PluginRequestFailureKind.Network)]
    public async Task RawHttpFailureIsClassifiedByItsStatus(HttpStatusCode? status, PluginRequestFailureKind kind)
    {
        using var scenario = new RetryScenario(_ => throw new HttpRequestException("raw", null, status));

        var error = await Assert.ThrowsAsync<PluginRequestException>(
            () => scenario.Service.TranslateAsync("Hello", "en", "de"));

        Assert.Equal(kind, error.FailureKind);
    }

    [Theory]
    [InlineData("plugin:second:b2", false, "b2")]
    [InlineData("plugin:second:b2", true, "b2")]
    [InlineData("plugin:unfetched:saved", false, "saved")]
    public async Task DefaultLlmTranslatesWithItsModel(string selection, bool segments, string model)
    {
        using var scenario = new DefaultLlmScenario(selection);

        await scenario.TranslateAsync(segments);

        Assert.Equal([$"{selection.Split(':')[1]}:{model}"], scenario.Requests);
    }

    [Theory]
    [InlineData("plugin:signed-out:c1", "Prompts.SelectedProviderUnavailable", "signed-out")]
    [InlineData("plugin:missing:x", "Prompts.SelectedProviderMissing", "missing · x")]
    [InlineData("plugin:second:retired", "Prompts.SelectedModelMissing", "retired", "second")]
    public async Task BrokenDefaultLlmRefusesInsteadOfUsingAnotherModel(
        string selection, string messageKey, params string[] messageArguments)
    {
        using var scenario = new DefaultLlmScenario(selection);

        foreach (var segments in new[] { false, true })
        {
            var error = await Assert.ThrowsAsync<PluginRequestException>(() => scenario.TranslateAsync(segments));
            Assert.Equal(PluginRequestFailureKind.Configuration, error.FailureKind);
            Assert.Equal(Loc.Instance.GetString(messageKey, [.. messageArguments]), error.Message);
        }

        Assert.Empty(scenario.Requests);
        Assert.False(scenario.Service.NeedsSourceLanguage("de"));
    }

    [Fact]
    public async Task TextThatNeedsNoTranslationPassesWithABrokenDefaultLlm()
    {
        using var scenario = new DefaultLlmScenario("plugin:missing:x");

        Assert.Equal(" ", await scenario.Service.TranslateAsync(" ", "en", "de"));
        Assert.Equal("Hallo", await scenario.Service.TranslateAsync("Hallo", "de-AT", "de"));
        Assert.Equal(["", " "], await scenario.Service.TranslateSegmentsAsync(["", " "], "en", "de"));
        Assert.Equal(["Hallo"], await scenario.Service.TranslateSegmentsAsync(["Hallo"], "de-AT", "de"));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData(" ", false)]
    public async Task WithoutADefaultLlmTheFirstAvailableProviderWithModelsTranslates(string? selection, bool segments)
    {
        using var scenario = new DefaultLlmScenario(selection);

        await scenario.TranslateAsync(segments);

        Assert.Equal(["first:a1"], scenario.Requests);
        Assert.False(scenario.Service.NeedsSourceLanguage("de"));
    }

    [Fact]
    public async Task ProviderWithoutModelsLeavesTranslationToTheLocalModel()
    {
        var provider = CreateProvider();
        provider.SetupGet(p => p.SupportedModels).Returns([]);
        using var manager = TestPluginManagerFactory.Create(llmProviders: [provider.Object]);
        using var service = new TranslationService(manager);
        // Loading the local model observes the canceled token.
        var canceled = new CancellationToken(canceled: true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.TranslateAsync("Hello", "en", "de", ct: canceled));
        Assert.True(service.NeedsSourceLanguage("de"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetryKeepsProviderAndModelWhenTheDefaultLlmChanges(bool segments)
    {
        using var scenario = new DefaultLlmScenario("plugin:second:b2");
        scenario.BeforeAnswer = () =>
        {
            if (scenario.Requests.Count > 1) return;
            scenario.SetDefault("plugin:first:a1");
            throw new PluginRequestException("busy", PluginRequestFailureKind.ServerError, 503);
        };

        await scenario.TranslateAsync(segments);

        Assert.Equal(["second:b2", "second:b2"], scenario.Requests);
    }

    [Fact]
    public void NextTokenIsNotThePadTokenTheModelConfigBans()
    {
        var config = LoadConfig("""
            {
              "bad_words_ids": [[5]],
              "decoder_start_token_id": 5,
              "eos_token_id": 0,
              "max_length": 512,
              "pad_token_id": 5
            }
            """);

        Assert.Equal(3, TranslationService.SelectNextToken([1f, 0f, 2f, 8f, 7f, 9f], config));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[[5]]")]
    public void NextTokenIsTheHighestScoringOneWhenItIsNotBanned(string badWordsIds)
    {
        var config = LoadConfig(
            $$"""{ "bad_words_ids": {{badWordsIds}}, "decoder_start_token_id": 5, "eos_token_id": 0 }""");

        Assert.Equal(3, TranslationService.SelectNextToken([1f, 0f, 2f, 8f, 7f, 6f], config));
    }

    [Fact]
    public void EmptyOutputIsNotATranslation()
    {
        Assert.False(TranslationService.IsUsableTranslation("", []));
    }

    [Fact]
    public void OutputStuckOnOneTokenAtTheLimitIsNotATranslation()
    {
        int[] tokens = [.. Enumerable.Range(1, 100), .. Enumerable.Repeat(7, 100)];

        Assert.False(TranslationService.IsUsableTranslation("嗨 嗨 嗨", tokens));
    }

    [Fact]
    public void VariedOutputAtTheLimitIsATranslation()
    {
        Assert.True(TranslationService.IsUsableTranslation("Wir haben uns", [.. Enumerable.Range(1, 200)]));
    }

    [Fact]
    public void RepeatedWordThatEndsBeforeTheLimitIsATranslation()
    {
        Assert.True(TranslationService.IsUsableTranslation("Nein nein nein", [.. Enumerable.Repeat(7, 60)]));
    }

    private static MarianConfig LoadConfig(string json)
    {
        var path = TestPaths.NewTempPath("TypeWhisper.MarianConfig");
        File.WriteAllText(path, json);
        try
        {
            return MarianConfig.Load(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // Answers each request, counted from 1, and records what was sent.
    private sealed class RetryScenario : IDisposable
    {
        private readonly PluginManager _manager;

        public RetryScenario(Func<int, string> answer) : this((request, _) => answer(request))
        {
        }

        public RetryScenario(Func<int, string, string> answer)
        {
            var provider = CreateProvider();
            provider.Setup(p => p.ProcessAsync(
                    It.IsAny<string>(), It.IsAny<string>(), "test", It.IsAny<CancellationToken>()))
                .Returns<string, string, string, CancellationToken>((_, text, _, _) =>
                {
                    Requests.Add(text);
                    return Task.FromResult(answer(Requests.Count, text));
                });
            _manager = TestPluginManagerFactory.Create(llmProviders: [provider.Object]);
            Service = new TranslationService(_manager);
        }

        public TranslationService Service { get; }
        public List<string> Requests { get; } = [];

        public void Dispose()
        {
            Service.Dispose();
            _manager.Dispose();
        }
    }

    // Offers, in this order: a provider without models, "signed-out", "first" and "second".
    private sealed class DefaultLlmScenario : IDisposable
    {
        private readonly PluginManager _manager;
        private readonly ISettingsService _settings;

        public DefaultLlmScenario(string? defaultLlm)
        {
            _manager = TestPluginManagerFactory.Create(llmProviders:
            [
                Create("unfetched", true), Create("signed-out", false, "c1"),
                Create("first", true, "a1", "a2"), Create("second", true, "b1", "b2"),
            ]);
            _settings = TestPluginManagerFactory.CreateSettings(
                new AppSettings { DefaultLlmProvider = defaultLlm }).Object;
            Service = new TranslationService(_manager, _settings,
                new PromptProcessingService(_manager, _settings, new MemoryService(_manager)));
        }

        public TranslationService Service { get; }
        public List<string> Requests { get; } = [];
        public Action? BeforeAnswer { get; set; }

        public void SetDefault(string selection) =>
            _settings.Update(current => current with { DefaultLlmProvider = selection });

        public Task TranslateAsync(bool segments) => segments
            ? Service.TranslateSegmentsAsync(["Hello"], "en", "de")
            : Service.TranslateAsync("Hello", "en", "de");

        public void Dispose()
        {
            Service.Dispose();
            _manager.Dispose();
        }

        private ILlmProviderRole Create(string id, bool available, params string[] models)
        {
            var provider = new Mock<ILlmProviderRole> { CallBase = true };
            provider.SetupGet(p => p.PluginId).Returns(id);
            provider.SetupGet(p => p.ProviderName).Returns(id);
            provider.SetupGet(p => p.IsAvailable).Returns(available);
            provider.SetupGet(p => p.SupportedModels).Returns([.. models.Select(model => new PluginModelInfo(model, model))]);
            provider.Setup(p => p.ProcessAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns<string, string, string, CancellationToken>((_, text, model, _) =>
                {
                    Requests.Add($"{id}:{model}");
                    BeforeAnswer?.Invoke();
                    return Task.FromResult(text);
                });
            return provider.Object;
        }
    }

    private static Mock<ILlmProviderRole> CreateProvider()
    {
        var provider = new Mock<ILlmProviderRole>();
        provider.SetupGet(p => p.IsAvailable).Returns(true);
        provider.SetupGet(p => p.PluginId).Returns("test-provider");
        provider.SetupGet(p => p.ProviderName).Returns("Test provider");
        provider.SetupGet(p => p.SupportedModels).Returns([new PluginModelInfo("test", "Test")]);
        return provider;
    }
}
