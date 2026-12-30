using System.Text.Json;
using Moq;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Core.Translation;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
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
        // Loading a model observes the canceled token; without a model NotSupportedException is thrown instead.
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

        var error = await Assert.ThrowsAsync<NotSupportedException>(() =>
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

        var text = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.TranslateAsync("Thank you.", source, target, ct: canceled));
        var segments = await Assert.ThrowsAsync<InvalidOperationException>(() =>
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
