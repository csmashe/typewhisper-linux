using System.Net;
using TypeWhisper.Plugin.OpenAi;
using static TypeWhisper.PluginSystem.Tests.ProviderListHandler;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class OpenAiModelRefreshTests
{
    private const string LlmSetting = "fetchedLLMModels";
    private const string TranscriptionSetting = "fetchedTranscriptionModels";
    private const string DateSetting = "fetchedApiModelsAtUtc";
    private const string ListA = "/v1/models key-a";
    private static readonly DateTimeOffset s_start = new(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void PublicConstructor_LeavesTheRefreshOffInTests()
    {
        using var sut = new OpenAiPlugin();
        Assert.False(sut.RefreshesModelsAutomatically);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(24)]
    [InlineData(-1)]
    public async Task Activation_WithAStaleList_ReplacesItAndKeepsTheSavedChoices(int? hoursAgo)
    {
        var host = HostWithList(hoursAgo is { } hours ? s_start - TimeSpan.FromHours(hours) : null);
        host.SetSetting("selectedLLMModel", "gpt-old");
        host.SetSetting("selectedModel", "whisper-1");
        var handler = new ProviderListHandler(_ => Models("gpt-3.5-turbo", "gpt-5.5", "gpt-transcribe", "gpt-4o-transcribe"));
        using var sut = CreatePlugin(handler, new SteppingClock(s_start));

        await sut.ActivateAsync(host);
        await sut.ModelRefreshTask;

        Assert.Equal([ListA], handler.Requests);
        Assert.Equal(["gpt-3.5-turbo", "gpt-5.5"], sut.SupportedModels.Select(m => m.Id));
        Assert.Equal(["gpt-transcribe", "gpt-4o-transcribe"], sut.TranscriptionModels.Select(m => m.Id));
        Assert.Equal(s_start, host.GetSetting<DateTimeOffset?>(DateSetting));
        Assert.Equal(1, host.CapabilityChanges);
        // The defaults stand in for models the list no longer has, but the saved choices stay.
        Assert.Equal("gpt-5.5", sut.SelectedLlmModelId);
        Assert.Equal("gpt-transcribe", sut.SelectedModelId);
        await sut.SetSettingValueAsync("selectedLLMModel", "gpt-5.5");
        await sut.SetSettingValueAsync("selectedLLMModel", "no-longer-listed");
        await sut.SetSettingValueAsync("selectedModel", "gpt-transcribe");
        Assert.Equal("gpt-old", host.GetSetting<string>("selectedLLMModel"));
        Assert.Equal("whisper-1", host.GetSetting<string>("selectedModel"));
        await sut.SetSettingValueAsync("selectedModel", "gpt-4o-transcribe");
        Assert.Equal("gpt-4o-transcribe", host.GetSetting<string>("selectedModel"));
    }

    [Fact]
    public async Task SavedChoices_ApplyAgainOnceTheListOffersThem()
    {
        var clock = new SteppingClock(s_start);
        var host = HostWithList(null);
        host.SetSetting("selectedLLMModel", "gpt-old");
        host.SetSetting("selectedModel", "whisper-1");
        var answer = () => Models("gpt-5.5", "gpt-transcribe");
        // ReSharper disable once AccessToModifiedClosure -- the test swaps the answer between refreshes on purpose.
        using var sut = CreatePlugin(new ProviderListHandler(_ => answer()), clock);
        await sut.ActivateAsync(host);
        await sut.ModelRefreshTask;
        Assert.Equal("gpt-5.5", sut.SelectedLlmModelId);

        answer = () => Models("gpt-5.5", "gpt-old", "gpt-transcribe", "whisper-1");
        clock.Advance(TimeSpan.FromHours(24));
        await sut.ModelRefreshTask;

        Assert.Equal("gpt-old", sut.SelectedLlmModelId);
        Assert.Equal("whisper-1", sut.SelectedModelId);
    }

    [Fact]
    public async Task Dictation_WithASavedModelTheListLacks_UsesTheDefaultUntilItIsListedAgain()
    {
        var clock = new SteppingClock(s_start);
        var host = HostWithList(null);
        host.SetSetting("selectedModel", "whisper-1");
        var answer = (HttpRequestMessage _) => Models("gpt-5.5", "gpt-transcribe");
        // ReSharper disable once AccessToModifiedClosure -- the test swaps the answer between refreshes on purpose.
        using var sut = CreatePlugin(new ProviderListHandler(request => answer(request)), clock);
        await sut.ActivateAsync(host);
        await sut.ModelRefreshTask;
        using var app = new SavedModelManager(sut, "whisper-1");

        Assert.Equal("gpt-transcribe", await app.AcquireAsync());
        // An API call with only "engine" loads the default that stands in, which is not a choice.
        Assert.Equal("gpt-transcribe", await app.AcquireInUseAsync());
        Assert.Equal("whisper-1", host.GetSetting<string>("selectedModel"));

        answer = _ => Models("gpt-5.5", "gpt-transcribe", "whisper-1");
        clock.Advance(TimeSpan.FromHours(24));
        await sut.ModelRefreshTask;

        Assert.Equal("whisper-1", await app.AcquireAsync());
    }

    [Fact]
    public async Task Dictation_WithOnlyTheAppsSavedModelMissing_KeepsItAsTheChoice()
    {
        var host = HostWithList(null);
        using var sut = CreatePlugin(new ProviderListHandler(_ => Models("gpt-5.5", "gpt-transcribe")), new SteppingClock(s_start));
        await sut.ActivateAsync(host);
        await sut.ModelRefreshTask;
        using var app = new SavedModelManager(sut, "whisper-1");

        Assert.Equal("gpt-transcribe", await app.AcquireAsync());
        Assert.Equal("whisper-1", host.GetSetting<string>("selectedModel"));
    }

    [Fact]
    public async Task ChatGptMode_RefreshesOnlyTheApiKeyList()
    {
        var host = HostWithList(null);
        host.SetSetting("authMode", "chatgpt");
        // Expired, so using the sign-in at all would first renew it.
        host.Secrets["oauth-access-token"] = "chat-token";
        host.Secrets["oauth-refresh-token"] = "chat-refresh";
        host.SetSetting("oauthExpiresAt", s_start - TimeSpan.FromDays(1));
        host.SetSetting("fetchedChatGPTModels", new List<OpenAiChatGptModel> { new("chat-only", "Chat", "list", null, null) });
        host.SetSetting("selectedChatGPTModel", "chat-only");
        var handler = new ProviderListHandler(_ => Models("gpt-5.5", "gpt-transcribe"));
        using var sut = CreatePlugin(handler, new SteppingClock(s_start));

        await sut.ActivateAsync(host);
        await sut.ModelRefreshTask;

        Assert.Equal([ListA], handler.Requests);
        Assert.Equal(["gpt-transcribe"], sut.TranscriptionModels.Select(m => m.Id));
        Assert.Equal(["chat-only"], sut.SupportedModels.Select(m => m.Id));
        Assert.Equal("chat-only", sut.SelectedLlmModelId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Activation_WithAFreshListOrNoKey_MakesNoRequest(bool configured)
    {
        var host = HostWithList(s_start - TimeSpan.FromHours(configured ? 23 : 48));
        if (!configured)
            host.Secrets.Clear();
        var handler = new ProviderListHandler(_ => Models("gpt-5.5"));
        using var sut = CreatePlugin(handler, new SteppingClock(s_start));

        await sut.ActivateAsync(host);
        await sut.ModelRefreshTask;

        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "secret response body")]
    [InlineData(HttpStatusCode.OK, """{"data":[]}""")]
    [InlineData(HttpStatusCode.OK, """{"data":[{"id":"unrelated-model"}]}""")]
    public async Task FailedOrEmptyRefresh_KeepsTheListAndTheHourlyCheckRetries(HttpStatusCode status, string body)
    {
        var clock = new SteppingClock(s_start);
        var old = s_start - TimeSpan.FromDays(2);
        var host = HostWithList(old);
        var answer = () => Json(body, status);
        // ReSharper disable once AccessToModifiedClosure -- the test swaps the answer between refreshes on purpose.
        using var sut = CreatePlugin(new ProviderListHandler(_ => answer()), clock);

        await sut.ActivateAsync(host);
        await sut.ModelRefreshTask;

        Assert.Equal(["gpt-old"], sut.SupportedModels.Select(m => m.Id));
        Assert.Equal(old, host.GetSetting<DateTimeOffset?>(DateSetting));
        Assert.Contains(host.Logs, line => line.StartsWith("OpenAI model list refresh failed", StringComparison.Ordinal));
        Assert.DoesNotContain(host.Logs, line => line.Contains("secret response body", StringComparison.Ordinal));

        answer = () => Models("gpt-5.5");
        clock.Advance(TimeSpan.FromHours(1));
        await sut.ModelRefreshTask;

        Assert.Equal(["gpt-5.5"], sut.SupportedModels.Select(m => m.Id));
        // The answer had no speech models, so those stay.
        Assert.Equal(["whisper-1"], sut.TranscriptionModels.Select(m => m.Id));
        Assert.Equal(s_start + TimeSpan.FromHours(1), sut.ApiModelsFetchedAt);
        await sut.DeactivateAsync();
        Assert.Equal(0, clock.ActiveTimerCount);
    }

    [Fact]
    public async Task KeyChange_DropsTheLateResultAndLoadsTheNewKeysList()
    {
        var entered = NewSignal();
        var release = NewSignal();
        var host = HostWithList(null);
        var handler = new ProviderListHandler(async request =>
        {
            if (KeyOf(request) != "key-a")
                return Models("gpt-b");
            entered.SetResult();
            await release.Task;
            return Models("gpt-a");
        });
        using var sut = CreatePlugin(handler, new SteppingClock(s_start));

        await sut.ActivateAsync(host);
        var late = sut.ModelRefreshTask;
        await entered.Task;
        await sut.SetApiKeyAsync("key-b");
        await sut.ModelRefreshTask;
        release.SetResult();
        await late;

        Assert.Equal([ListA, "/v1/models key-b"], handler.Requests);
        Assert.Equal("gpt-b", Assert.Single(host.GetSetting<List<OpenAiFetchedModel>>(LlmSetting)!).Id);
    }

    [Fact]
    public async Task KeyRemoval_DropsTheListAndItsDateWithoutARequest()
    {
        var handler = new ProviderListHandler(_ => Models("gpt-5.5"));
        using var sut = CreatePlugin(handler, new SteppingClock(s_start));
        var host = HostWithList(s_start);
        host.SetSetting("selectedLLMModel", "gpt-old");
        await sut.ActivateAsync(host);

        await sut.SetApiKeyAsync("");
        await sut.ModelRefreshTask;

        Assert.Empty(handler.Requests);
        Assert.Null(host.GetSetting<DateTimeOffset?>(DateSetting));
        Assert.DoesNotContain("gpt-old", sut.SupportedModels.Select(m => m.Id));
        Assert.Equal("gpt-old", sut.SelectedLlmModelId);
    }

    [Fact]
    public async Task SelectionDuringRefresh_StaysSavedWhenTheNewCatalogDropsIt()
    {
        var entered = NewSignal();
        var release = NewSignal();
        var host = HostWithList(null);
        host.SetSetting(LlmSetting, new List<OpenAiFetchedModel> { new("gpt-old", null), new("gpt-choice", null) });
        host.SetSetting("selectedLLMModel", "gpt-old");
        using var sut = CreatePlugin(new ProviderListHandler(async _ =>
        {
            entered.SetResult();
            await release.Task;
            return Models("gpt-replacement");
        }), new SteppingClock(s_start));

        await sut.ActivateAsync(host);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await sut.SetSettingValueAsync("selectedLLMModel", "gpt-choice");
        }
        finally
        {
            release.TrySetResult();
        }
        await sut.ModelRefreshTask;

        Assert.Equal("gpt-replacement", sut.SelectedLlmModelId);
        await sut.SetSettingValueAsync("selectedLLMModel", "gpt-replacement");
        Assert.Equal("gpt-choice", host.GetSetting<string>("selectedLLMModel"));
    }

    [Theory]
    [InlineData("deactivate", "gpt-old")]
    [InlineData("refresh", "gpt-manual")]
    [InlineData("switch mode", "gpt-late")]
    public async Task LateBackgroundResult_IsSavedOnlyWhileNothingReplacedIt(string action, string expected)
    {
        var entered = NewSignal();
        var release = NewSignal();
        var first = 1;
        var host = HostWithList(null);
        using var sut = CreatePlugin(new ProviderListHandler(async _ =>
        {
            if (Interlocked.Exchange(ref first, 0) == 0)
                return Models("gpt-manual");
            entered.SetResult();
            await release.Task;
            return Models("gpt-late");
        }), new SteppingClock(s_start));

        await sut.ActivateAsync(host);
        var late = sut.ModelRefreshTask;
        await entered.Task;
        switch (action)
        {
            case "refresh":
                await sut.RefreshModelCatalogAsync();
                break;
            case "deactivate":
                await sut.DeactivateAsync();
                break;
            default:
                await sut.SetSettingValueAsync("authMode", "chatgpt");
                break;
        }
        release.SetResult();
        await late;

        Assert.Equal(expected, Assert.Single(host.GetSetting<List<OpenAiFetchedModel>>(LlmSetting)!).Id);
    }

    [Fact]
    public async Task FailedWrite_StillNotifiesTheHostOnceTheRetrySucceeds()
    {
        var clock = new SteppingClock(s_start);
        var host = HostWithList(null);
        host.FailingSettingKey = DateSetting;
        using var sut = CreatePlugin(new ProviderListHandler(_ => Models("gpt-5.5", "gpt-transcribe")), clock);
        await sut.ActivateAsync(host);
        await sut.ModelRefreshTask;
        Assert.Equal(0, host.CapabilityChanges);

        host.FailingSettingKey = null;
        clock.Advance(TimeSpan.FromHours(1));
        await sut.ModelRefreshTask;

        Assert.Equal(1, host.CapabilityChanges);
        Assert.Equal(["gpt-5.5"], sut.SupportedModels.Select(m => m.Id));
        Assert.Equal(["gpt-transcribe"], sut.TranscriptionModels.Select(m => m.Id));
    }

    [Fact]
    public async Task KeyChange_SurvivesDeactivationWhileTheKeyIsStored()
    {
        var host = HostWithList(s_start);
        using var sut = CreatePlugin(new ProviderListHandler(_ => Models("gpt-5.5", "gpt-transcribe")), new SteppingClock(s_start));
        await sut.ActivateAsync(host);
        host.BeforeSecretStored = sut.DeactivateAsync;

        await sut.SetApiKeyAsync("key-b");

        Assert.Equal("key-b", host.Secrets["api-key"]);
        Assert.Equal(0, host.CapabilityChanges);
    }

    private static OpenAiPlugin CreatePlugin(HttpMessageHandler handler, SteppingClock clock) =>
        new(new HttpClient(handler), refreshModelsAutomatically: true, clock: clock);

    private static RefreshTestHost HostWithList(DateTimeOffset? fetchedAt)
    {
        var host = new RefreshTestHost { Secrets = { ["api-key"] = "key-a" } };
        host.SetSetting(LlmSetting, new List<OpenAiFetchedModel> { new("gpt-old", null) });
        host.SetSetting(TranscriptionSetting, new List<OpenAiFetchedModel> { new("whisper-1", null) });
        host.SetSetting(DateSetting, fetchedAt);
        return host;
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
