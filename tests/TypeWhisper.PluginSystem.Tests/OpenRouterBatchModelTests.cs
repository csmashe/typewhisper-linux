using System.Reflection;
using Moq;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Plugin.OpenRouter;
using TypeWhisper.PluginSDK;
using TypeWhisper.Tests;
using static TypeWhisper.PluginSystem.Tests.ProviderListHandler;

namespace TypeWhisper.PluginSystem.Tests;

/// <summary>OpenRouter lists ":batch" models that only its Batch API serves, which the app never calls.</summary>
public sealed class OpenRouterBatchModelTests
{
    private const string BatchText = "openai/gpt-4o-mini:batch";
    private const string BatchSpeech = "mistralai/voxtral-mini:batch";
    private static readonly string[] s_text = ["openrouter/free", "openai/gpt-4o-mini", "some/model:free"];
    private static readonly string[] s_speech = ["mistralai/voxtral-mini", OpenRouterPlugin.DefaultTranscriptionModelId];

    [Fact]
    public async Task Refresh_OffersEveryModelExceptBatchOnes()
    {
        using var sut = CreatePlugin(new ProviderListHandler(ListsWithBatchModels));
        await sut.ActivateAsync(CreateHost());

        await sut.RefreshModelCatalogAsync();

        AssertOffersNoBatchModel(sut);
    }

    [Fact]
    public async Task ListsSavedByAnOlderVersion_OfferEveryModelExceptBatchOnes()
    {
        var host = CreateHost();
        host.SetSetting("fetchedModels", Saved([.. s_text, BatchText]));
        host.SetSetting("fetchedTranscriptionModels", Saved([.. s_speech, BatchSpeech]));
        var handler = new ProviderListHandler(ListsWithBatchModels);
        using var sut = CreatePlugin(handler);

        await sut.ActivateAsync(host);

        Assert.Empty(handler.Requests);
        AssertOffersNoBatchModel(sut);
    }

    [Fact]
    public async Task Dictation_WithASavedBatchModel_UsesTheDefaultAndKeepsTheChoice()
    {
        var host = CreateHost();
        host.SetSetting("selectedTranscriptionModel", BatchSpeech);
        using var sut = CreatePlugin(new ProviderListHandler(ListsWithBatchModels));
        await sut.ActivateAsync(host);
        await sut.RefreshModelCatalogAsync();
        using var app = new SavedModelManager(sut, BatchSpeech);

        Assert.Equal(OpenRouterPlugin.DefaultTranscriptionModelId, await app.AcquireAsync());
        Assert.Equal(BatchSpeech, host.GetSetting<string>("selectedTranscriptionModel"));
    }

    [Fact]
    public async Task Prompt_WithASavedBatchModel_NamesTheModelAndSendsNothing()
    {
        var handler = new ProviderListHandler(ListsWithBatchModels);
        using var sut = CreatePlugin(handler);
        await sut.ActivateAsync(CreateHost());
        await sut.RefreshModelCatalogAsync();
        var listRequests = handler.Requests;
        var directory = TestPaths.CreateTempDirectory("TypeWhisper.OpenRouterBatch");
        try
        {
            var settings = new Mock<ISettingsService>();
            settings.SetupGet(service => service.Current).Returns(new AppSettings());
            var profiles = new Mock<IProfileService>();
            profiles.SetupGet(service => service.Profiles).Returns([]);
            using var plugins = new PluginManager(
                new PluginLoader(Path.Join(directory, "PluginData")),
                new PluginEventBus(),
                Mock.Of<IActiveWindowService>(), profiles.Object, settings.Object, []);
            typeof(PluginManager)
                .GetField("_llmProviders", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(plugins, new List<ILlmProviderRole> { sut });
            var prompts = new PromptProcessingService(plugins, settings.Object, new MemoryService(plugins));
            var action = new PromptAction
            {
                Id = "rewrite",
                Name = "Rewrite",
                SystemPrompt = "Rewrite this",
                ProviderOverride = $"plugin:{sut.PluginId}:{BatchText}",
            };

            var error = await Assert.ThrowsAsync<PluginRequestException>(
                () => prompts.ProcessAsync(action, "hello", ct: CancellationToken.None));

            Assert.Equal(Loc.Instance.GetString("Prompts.SelectedModelMissing", BatchText, "OpenRouter"), error.Message);
            Assert.Equal(listRequests, handler.Requests);
        }
        finally
        {
            TestPaths.DeleteDirectory(directory);
        }
    }

    private static HttpResponseMessage ListsWithBatchModels(HttpRequestMessage request) =>
        request.RequestUri!.Query.Length > 0 ? Models([.. s_speech, BatchSpeech]) : Models([.. s_text, BatchText]);

    private static OpenRouterPlugin CreatePlugin(HttpMessageHandler handler) => new(new HttpClient(handler));

    private static RefreshTestHost CreateHost() => new() { Secrets = { ["api-key"] = "key-a" } };

    private static List<OpenRouterFetchedModel> Saved(string[] ids) => [.. ids.Select(id => new OpenRouterFetchedModel(id, id, "0", "0"))];

    private static void AssertOffersNoBatchModel(OpenRouterPlugin sut)
    {
        Assert.Equal(s_text, sut.SupportedModels.Select(model => model.Id));
        Assert.Equal(s_speech, sut.TranscriptionModels.Select(model => model.Id));
    }
}
