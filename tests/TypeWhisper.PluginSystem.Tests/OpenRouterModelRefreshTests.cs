using System.Net;
using TypeWhisper.Plugin.OpenRouter;
using static TypeWhisper.PluginSystem.Tests.ProviderListHandler;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class OpenRouterModelRefreshTests
{
    private const string TextSetting = "fetchedModels";
    private const string TextDateSetting = "fetchedModelsAtUtc";
    private const string AudioSetting = "fetchedTranscriptionModels";
    private const string AudioDateSetting = "fetchedTranscriptionModelsAtUtc";
    private const string TextRequest = "/api/v1/models key-a";
    private const string AudioRequest = "/api/v1/models?output_modalities=transcription key-a";
    // A public list, so it goes out without the key.
    private const string AbilitiesRequest = "/api/v1/audio/transcriptions/models ";
    private static readonly DateTimeOffset s_start = new(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void PublicConstructor_LeavesTheRefreshOffInTests()
    {
        using var sut = new OpenRouterPlugin();
        Assert.False(sut.RefreshesModelsAutomatically);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(24)]
    [InlineData(-1)]
    public async Task Activation_WithStaleLists_ReplacesThemAndKeepsTheSavedChoices(int? hoursAgo)
    {
        DateTimeOffset? fetchedAt = hoursAgo is { } hours ? s_start - TimeSpan.FromHours(hours) : null;
        var host = HostWithLists(fetchedAt, fetchedAt);
        host.SetSetting("selectedLlmModel", "old/text");
        host.SetSetting("selectedTranscriptionModel", "old/audio");
        var handler = new ProviderListHandler(Answer("new/text", "new/audio", OpenRouterPlugin.DefaultTranscriptionModelId));
        using var sut = CreatePlugin(handler, new SteppingClock(s_start));

        await sut.ActivateAsync(host);
        await sut.CatalogRefreshTask;

        Assert.Equal([TextRequest, AbilitiesRequest, AudioRequest], handler.Requests);
        Assert.Equal(["openrouter/free", "new/text"], sut.SupportedModels.Select(m => m.Id));
        Assert.Equal(["new/audio", OpenRouterPlugin.DefaultTranscriptionModelId], sut.TranscriptionModels.Select(m => m.Id));
        Assert.Equal(s_start, host.GetSetting<DateTimeOffset?>(TextDateSetting));
        Assert.Equal(s_start, host.GetSetting<DateTimeOffset?>(AudioDateSetting));
        Assert.Equal(1, host.CapabilityChanges);
        // The defaults stand in for models the lists no longer have, but the saved choices stay.
        Assert.Equal(OpenRouterPlugin.DefaultLlmModelId, sut.SelectedLlmModelId);
        Assert.Equal(OpenRouterPlugin.DefaultTranscriptionModelId, sut.SelectedModelId);
        await sut.SetSettingValueAsync("selectedLlmModel", OpenRouterPlugin.DefaultLlmModelId);
        await sut.SetSettingValueAsync("selectedTranscriptionModel", OpenRouterPlugin.DefaultTranscriptionModelId);
        await sut.SetSettingValueAsync("selectedTranscriptionModel", "no-longer/listed");
        Assert.Equal("old/text", host.GetSetting<string>("selectedLlmModel"));
        Assert.Equal("old/audio", host.GetSetting<string>("selectedTranscriptionModel"));
        await sut.SetSettingValueAsync("selectedTranscriptionModel", "new/audio");
        Assert.Equal("new/audio", host.GetSetting<string>("selectedTranscriptionModel"));
    }

    [Fact]
    public async Task Dictation_WithASavedModelTheListLacks_UsesTheDefaultUntilItIsListedAgain()
    {
        var clock = new SteppingClock(s_start);
        var host = HostWithLists(null, null);
        host.SetSetting("selectedTranscriptionModel", "old/audio");
        var answer = Answer("new/text", OpenRouterPlugin.DefaultTranscriptionModelId);
        // ReSharper disable once AccessToModifiedClosure -- the test swaps the answer between refreshes on purpose.
        using var sut = CreatePlugin(new ProviderListHandler(request => answer(request)), clock);
        await sut.ActivateAsync(host);
        await sut.CatalogRefreshTask;
        using var app = new SavedModelManager(sut, "old/audio");

        Assert.Equal(OpenRouterPlugin.DefaultTranscriptionModelId, await app.AcquireAsync());
        // An API call with only "engine" loads the default that stands in, which is not a choice.
        Assert.Equal(OpenRouterPlugin.DefaultTranscriptionModelId, await app.AcquireInUseAsync());
        Assert.Equal("old/audio", host.GetSetting<string>("selectedTranscriptionModel"));

        answer = Answer("new/text", OpenRouterPlugin.DefaultTranscriptionModelId, "old/audio");
        clock.Advance(TimeSpan.FromHours(24));
        await sut.CatalogRefreshTask;

        Assert.Equal("old/audio", await app.AcquireAsync());
    }

    [Fact]
    public async Task Dictation_WithOnlyTheAppsSavedModelMissing_KeepsItAsTheChoice()
    {
        var host = HostWithLists(null, null);
        using var sut = CreatePlugin(new ProviderListHandler(Answer("new/text", OpenRouterPlugin.DefaultTranscriptionModelId)), new SteppingClock(s_start));
        await sut.ActivateAsync(host);
        await sut.CatalogRefreshTask;
        using var app = new SavedModelManager(sut, "old/audio");

        Assert.Equal(OpenRouterPlugin.DefaultTranscriptionModelId, await app.AcquireAsync());
        Assert.Equal("old/audio", host.GetSetting<string>("selectedTranscriptionModel"));
    }

    [Theory]
    [InlineData(1, 48, AbilitiesRequest, AudioRequest)]
    [InlineData(48, 1, TextRequest)]
    public async Task Activation_LoadsOnlyTheStaleList(int textHoursAgo, int audioHoursAgo, params string[] expected)
    {
        var handler = new ProviderListHandler(Answer("new/text", "new/audio"));
        using var sut = CreatePlugin(handler, new SteppingClock(s_start));

        await sut.ActivateAsync(HostWithLists(
            s_start - TimeSpan.FromHours(textHoursAgo), s_start - TimeSpan.FromHours(audioHoursAgo)));
        await sut.CatalogRefreshTask;

        Assert.Equal(expected, handler.Requests);
        Assert.Equal(textHoursAgo == 48 ? s_start : s_start - TimeSpan.FromHours(1), sut.ModelsFetchedAt);
        Assert.Equal(audioHoursAgo == 48 ? s_start : s_start - TimeSpan.FromHours(1), sut.TranscriptionModelsFetchedAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Activation_WithFreshListsOrNoKey_MakesNoRequest(bool configured)
    {
        var fetchedAt = s_start - TimeSpan.FromHours(configured ? 23 : 48);
        var host = HostWithLists(fetchedAt, fetchedAt);
        if (!configured)
            host.Secrets.Clear();
        var handler = new ProviderListHandler(Answer("new/text", "new/audio"));
        using var sut = CreatePlugin(handler, new SteppingClock(s_start));

        await sut.ActivateAsync(host);
        await sut.CatalogRefreshTask;

        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "secret response body")]
    [InlineData(HttpStatusCode.OK, """{"data":[]}""")]
    public async Task OneFailedList_KeepsItsModelsAndDateAndIsRetriedAlone(HttpStatusCode status, string body)
    {
        var clock = new SteppingClock(s_start);
        var old = s_start - TimeSpan.FromDays(2);
        var host = HostWithLists(old, old);
        var failing = true;
        var handler = new ProviderListHandler(request =>
            // ReSharper disable once AccessToModifiedClosure -- the test swaps the answer between refreshes on purpose.
            failing && request.RequestUri!.Query.Length > 0 ? Json(body, status) : Answer("new/text", "new/audio")(request));
        using var sut = CreatePlugin(handler, clock);

        await sut.ActivateAsync(host);
        await sut.CatalogRefreshTask;

        Assert.Equal(s_start, sut.ModelsFetchedAt);
        Assert.Equal(["old/audio"], sut.TranscriptionModels.Select(m => m.Id));
        Assert.Equal(old, host.GetSetting<DateTimeOffset?>(AudioDateSetting));
        Assert.Contains(host.Logs, line => line.StartsWith("OpenRouter model list refresh failed", StringComparison.Ordinal));
        Assert.DoesNotContain(host.Logs, line => line.Contains("secret response body", StringComparison.Ordinal));

        failing = false;
        clock.Advance(TimeSpan.FromHours(1));
        await sut.CatalogRefreshTask;

        Assert.Equal([TextRequest, AbilitiesRequest, AudioRequest, AbilitiesRequest, AudioRequest], handler.Requests);
        Assert.Equal(["new/audio"], sut.TranscriptionModels.Select(m => m.Id));
        await sut.DeactivateAsync();
        Assert.Equal(0, clock.ActiveTimerCount);
    }

    [Fact]
    public async Task KeyChange_DropsTheLateResultAndLoadsStaleListsWithTheNewKey()
    {
        var entered = NewSignal();
        var release = NewSignal();
        var host = HostWithLists(null, null);
        using var sut = CreatePlugin(new ProviderListHandler(async request =>
        {
            if (KeyOf(request) != "key-a")
                return Answer("b/text", "b/audio")(request);
            entered.TrySetResult();
            await release.Task;
            return Answer("a/text", "a/audio")(request);
        }), new SteppingClock(s_start));

        await sut.ActivateAsync(host);
        var late = sut.CatalogRefreshTask;
        await entered.Task;
        await sut.SetApiKeyAsync("key-b");
        await sut.CatalogRefreshTask;
        release.SetResult();
        await late;

        Assert.Equal(["openrouter/free", "b/text"], host.GetSetting<List<OpenRouterFetchedModel>>(TextSetting)!.Select(m => m.Id));
        Assert.Equal(["b/audio"], sut.TranscriptionModels.Select(m => m.Id));
    }

    [Fact]
    public async Task ValidationOfTheOldKey_LeavesTheNewKeysRefreshRunning()
    {
        var checking = NewSignal();
        var check = NewSignal();
        var refreshing = NewSignal();
        var refresh = NewSignal();
        using var sut = CreatePlugin(new ProviderListHandler(async request =>
        {
            var oldKey = KeyOf(request) == "key-a";
            (oldKey ? checking : refreshing).TrySetResult();
            await (oldKey ? check : refresh).Task;
            return Answer("b/text", "b/audio")(request);
        }), new SteppingClock(s_start));
        await sut.ActivateAsync(HostWithLists(null, null));

        var validation = sut.ValidateAsync();
        await checking.Task;
        await sut.SetApiKeyAsync("key-b");
        await refreshing.Task;
        check.SetResult();
        Assert.True((await validation.WaitAsync(TimeSpan.FromSeconds(10)))!.IsSuccess);
        refresh.SetResult();
        await sut.CatalogRefreshTask;

        Assert.Equal(["b/audio"], sut.TranscriptionModels.Select(m => m.Id));
        Assert.Equal(s_start, sut.ModelsFetchedAt);
    }

    [Theory]
    [InlineData("deactivate")]
    [InlineData("refresh")]
    [InlineData("validate")]
    public async Task LateBackgroundResult_IsDroppedAfterDeactivationOrAManualRefresh(string action)
    {
        var entered = NewSignal();
        var release = NewSignal();
        var first = 1;
        var host = HostWithLists(null, null);
        using var sut = CreatePlugin(new ProviderListHandler(async request =>
        {
            if (Interlocked.Exchange(ref first, 0) == 0)
                return Answer("manual/text", "manual/audio")(request);
            entered.SetResult();
            await release.Task;
            return Answer("late/text", "late/audio")(request);
        }), new SteppingClock(s_start));

        await sut.ActivateAsync(host);
        var late = sut.CatalogRefreshTask;
        await entered.Task;
        switch (action)
        {
            case "refresh":
                await sut.RefreshModelCatalogAsync();
                break;
            case "validate":
                Assert.True((await sut.ValidateAsync())!.IsSuccess);
                break;
            default:
                await sut.DeactivateAsync();
                break;
        }
        release.SetResult();
        await late;

        var saved = host.GetSetting<List<OpenRouterFetchedModel>>(TextSetting)!.Select(m => m.Id).ToArray();
        Assert.Contains(action == "deactivate" ? "old/text" : "manual/text", saved);
        Assert.Equal(action == "deactivate" ? null : s_start, host.GetSetting<DateTimeOffset?>(TextDateSetting));
    }

    [Fact]
    public async Task FailedWrite_StillNotifiesTheHostOnceTheRetrySucceeds()
    {
        var clock = new SteppingClock(s_start);
        var host = HostWithLists(null, null);
        host.FailingSettingKey = AudioDateSetting;
        using var sut = CreatePlugin(new ProviderListHandler(Answer("new/text", "new/audio")), clock);
        await sut.ActivateAsync(host);
        await sut.CatalogRefreshTask;
        Assert.Equal(0, host.CapabilityChanges);
        Assert.Equal(["openrouter/free", "old/text"], sut.SupportedModels.Select(m => m.Id));
        Assert.Equal(["old/audio"], sut.TranscriptionModels.Select(m => m.Id));

        host.FailingSettingKey = null;
        clock.Advance(TimeSpan.FromHours(1));
        await sut.CatalogRefreshTask;

        Assert.Equal(1, host.CapabilityChanges);
        Assert.Equal(["openrouter/free", "new/text"], sut.SupportedModels.Select(m => m.Id));
        Assert.Equal(["new/audio"], sut.TranscriptionModels.Select(m => m.Id));
    }

    [Fact]
    public async Task KeyChange_SurvivesDeactivationWhileTheKeyIsStored()
    {
        var host = HostWithLists(s_start, s_start);
        // Only going from no key to a key notifies the host.
        host.Secrets.Clear();
        using var sut = CreatePlugin(new ProviderListHandler(Answer("new/text", "new/audio")), new SteppingClock(s_start));
        await sut.ActivateAsync(host);
        host.BeforeSecretStored = sut.DeactivateAsync;

        await sut.SetApiKeyAsync("key-b");

        Assert.Equal("key-b", host.Secrets["api-key"]);
        Assert.Equal(0, host.CapabilityChanges);
    }

    private static Func<HttpRequestMessage, HttpResponseMessage> Answer(string text, params string[] audio) => request =>
        request.RequestUri!.Query.Length > 0 ? Models(audio) : Models(text);

    private static OpenRouterPlugin CreatePlugin(HttpMessageHandler handler, SteppingClock clock) =>
        new(new HttpClient(handler), refreshModelsAutomatically: true, clock: clock);

    private static RefreshTestHost HostWithLists(DateTimeOffset? textAt, DateTimeOffset? audioAt)
    {
        var host = new RefreshTestHost { Secrets = { ["api-key"] = "key-a" } };
        host.SetSetting(TextSetting, new List<OpenRouterFetchedModel> { new("old/text", "Old", "0", "0") });
        host.SetSetting(TextDateSetting, textAt);
        host.SetSetting(AudioSetting, new List<OpenRouterFetchedModel> { new("old/audio", "Old", "0", "0") });
        host.SetSetting(AudioDateSetting, audioAt);
        return host;
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
