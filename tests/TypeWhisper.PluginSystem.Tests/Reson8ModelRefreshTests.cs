using System.Collections.Concurrent;
using System.Net;
using System.Text;
using TypeWhisper.Plugin.Reson8;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class Reson8ModelRefreshTests
{
    private const string CustomList = "api.reson8.dev/v1/custom-model key-a";
    private const string ModelList = "api.reson8.dev/v1/model key-a";
    private static readonly DateTimeOffset s_start = new(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void PublicConstructor_LeavesTheRefreshOffInTests()
    {
        using var sut = new Reson8Plugin();
        Assert.False(sut.RefreshesModelsAutomatically);
    }

    [Fact]
    public async Task Refresh_LoadsBothListsAndRepeatsOnlyOnceTheyAreADayOld()
    {
        var clock = new SteppingClock(s_start);
        var host = NewHost();
        var handler = new ListHandler(request => Task.FromResult(IsCustom(request) ? Custom("custom-a") : Listed()));
        using var sut = CreatePlugin(handler, clock);

        await sut.ActivateAsync(host);
        await sut.ModelRefreshTask;

        Assert.Equal([CustomList, ModelList], handler.Requests);
        Assert.Equal("custom-a", Assert.Single(sut.FetchedCustomModels).Id);
        Assert.Equal("resonant-1", Assert.Single(sut.FetchedListedModels).Id);
        Assert.Equal(s_start, sut.ModelListsFetchedAt);
        Assert.Equal(1, host.CapabilityChanges);

        // The date is saved with the lists, so a restart within the day stays offline.
        await sut.DeactivateAsync();
        Assert.Equal(0, clock.ActiveTimerCount);
        clock.Advance(TimeSpan.FromHours(22.5));
        await sut.ActivateAsync(host);
        clock.Advance(TimeSpan.FromHours(1));
        await sut.ModelRefreshTask;
        Assert.Equal(2, handler.Requests.Length);

        clock.Advance(TimeSpan.FromHours(1));
        await sut.ModelRefreshTask;
        Assert.Equal(4, handler.Requests.Length);
        Assert.Equal(s_start + TimeSpan.FromHours(24.5), sut.ModelListsFetchedAt);
        // Unchanged lists don't make the host rebuild anything.
        Assert.Equal(1, host.CapabilityChanges);
    }

    [Fact]
    public async Task Refresh_KeepsTheSavedModelAndAppliesItAgainOnceItIsOffered()
    {
        var clock = new SteppingClock(s_start);
        var host = NewHost();
        host.SetSetting("selectedModel", "custom-a");
        var offered = "custom-b";
        // ReSharper disable once AccessToModifiedClosure -- the test changes the account's models between refreshes on purpose.
        using var sut = CreatePlugin(new ListHandler(request => Task.FromResult(IsCustom(request) ? Custom(offered) : Listed())), clock);

        await sut.ActivateAsync(host);
        await sut.ModelRefreshTask;

        Assert.Equal(Reson8Plugin.DefaultModelId, sut.SelectedModelId);
        Assert.Equal("custom-a", host.GetSetting<string>("selectedModel"));
        // The pane writes back what it shows, which must stay the saved model.
        Assert.Equal("custom-a", await sut.GetSettingValueAsync("selectedModel"));

        // An API call with only "engine" loads the default that stands in, which is not a choice.
        using (var app = new SavedModelManager(sut, "custom-a"))
        {
            Assert.Equal(Reson8Plugin.DefaultModelId, await app.AcquireAsync());
            Assert.Equal(Reson8Plugin.DefaultModelId, await app.AcquireInUseAsync());
        }

        Assert.Equal("custom-a", host.GetSetting<string>("selectedModel"));

        offered = "custom-a";
        clock.Advance(TimeSpan.FromHours(24));
        await sut.ModelRefreshTask;
        Assert.Equal("custom-a", sut.SelectedModelId);
    }

    [Fact]
    public async Task SettingsPane_CanReplaceAnUnavailableModelWithTheDefault()
    {
        var host = NewHost();
        host.SetSetting("selectedModel", "custom-a");
        using var sut = CreatePlugin(
            new ListHandler(request => Task.FromResult(IsCustom(request) ? Custom("custom-b") : Listed())),
            new SteppingClock(s_start));
        await sut.ActivateAsync(host);
        await sut.ModelRefreshTask;

        await sut.SetSettingValueAsync("selectedModel", Reson8Plugin.DefaultModelId);

        Assert.Equal(Reson8Plugin.DefaultModelId, host.GetSetting<string>("selectedModel"));
    }

    [Theory]
    [InlineData(false, HttpStatusCode.ServiceUnavailable, false)]
    [InlineData(true, HttpStatusCode.ServiceUnavailable, false)]
    // A proxy without the model list answers 404 every time, which counts as loaded.
    [InlineData(false, HttpStatusCode.NotFound, true)]
    [InlineData(true, HttpStatusCode.NotFound, false)]
    public async Task OneListFailing_KeepsItsEntriesAndRecordsTheDateOnlyWhenComplete(bool customFails, HttpStatusCode status, bool complete)
    {
        var clock = new SteppingClock(s_start);
        var failing = false;
        // ReSharper disable AccessToModifiedClosure -- the test breaks the provider between refreshes on purpose.
        var handler = new ListHandler(request => Task.FromResult(
            failing && IsCustom(request) == customFails ? Json("{}", status)
            : IsCustom(request) ? Custom(failing ? "custom-new" : "custom-old")
            : Listed()));
        // ReSharper restore AccessToModifiedClosure
        using var sut = CreatePlugin(handler, clock);
        await sut.ActivateAsync(NewHost());
        await sut.ModelRefreshTask;

        failing = true;
        clock.Advance(TimeSpan.FromHours(24));
        await sut.ModelRefreshTask;

        Assert.Equal(customFails ? "custom-old" : "custom-new", Assert.Single(sut.FetchedCustomModels).Id);
        Assert.Single(sut.FetchedListedModels);
        Assert.Equal(complete ? s_start + TimeSpan.FromHours(24) : s_start, sut.ModelListsFetchedAt);

        clock.Advance(TimeSpan.FromHours(1));
        await sut.ModelRefreshTask;
        Assert.Equal(complete ? 4 : 6, handler.Requests.Length);
    }

    [Fact]
    public async Task ConnectionChange_WaitsForTheWholeSaveSoANewKeyNeverReachesTheOldServer()
    {
        var clock = new SteppingClock(s_start);
        var handler = new ListHandler(request => Task.FromResult(IsCustom(request) ? Custom("custom-a") : Listed()));
        using var sut = CreatePlugin(handler, clock);
        await sut.ActivateAsync(NewHost());
        await sut.ModelRefreshTask;

        // The settings pane saves one field after another.
        await sut.SetSettingValueAsync("api-key", "key-b");
        await sut.SetSettingValueAsync("customBaseURL", "https://proxy.example.test");
        await sut.SetSettingValueAsync("customAuthHeader", null);
        Assert.Null(sut.ModelListsFetchedAt);
        await AdvancePastSettleDelayAsync(sut, clock);

        Assert.Equal(
            [CustomList, ModelList, "proxy.example.test/v1/custom-model key-b", "proxy.example.test/v1/model key-b"],
            handler.Requests);
        Assert.NotNull(sut.ModelListsFetchedAt);
    }

    [Theory]
    [InlineData("customBaseURL", "https://proxy.example.test")]
    [InlineData("customAuthHeader", "X-Changed")]
    // Saved between the key and the URL, which the pane then never reaches.
    [InlineData("fillerMode", "clean")]
    public async Task FailedSave_CancelsTheRefreshTheNewKeyScheduled(string failing, string value)
    {
        var clock = new SteppingClock(s_start);
        var host = NewHost();
        var handler = new ListHandler(request => Task.FromResult(IsCustom(request) ? Custom("custom-a") : Listed()));
        using var sut = CreatePlugin(handler, clock);
        await sut.ActivateAsync(host);
        await sut.ModelRefreshTask;

        await sut.SetSettingValueAsync("api-key", "key-b");
        host.FailingSettingKey = failing;
        await Assert.ThrowsAsync<IOException>(() => sut.SetSettingValueAsync(failing, value));
        await AdvancePastSettleDelayAsync(sut, clock);
        Assert.Equal([CustomList, ModelList], handler.Requests);

        // A key saved on its own still refreshes.
        await sut.SetSettingValueAsync("api-key", "key-c");
        await AdvancePastSettleDelayAsync(sut, clock);
        Assert.Equal(
            [CustomList, ModelList, "api.reson8.dev/v1/custom-model key-c", "api.reson8.dev/v1/model key-c"],
            handler.Requests);
    }

    [Theory]
    [InlineData("api-key", "")]
    [InlineData("customBaseURL", "not a url")]
    [InlineData("customAuthHeader", "not a header")]
    public async Task ConnectionThatCannotBeUsed_StartsNoRefresh(string key, string value)
    {
        var handler = new ListHandler(request => Task.FromResult(IsCustom(request) ? Custom("custom-a") : Listed()));
        using var sut = CreatePlugin(handler, new SteppingClock(s_start));
        await sut.ActivateAsync(NewHost());
        await sut.ModelRefreshTask;

        await sut.SetSettingValueAsync(key, value);

        Assert.True(sut.ModelRefreshTask.IsCompleted);
        Assert.Equal(2, handler.Requests.Length);
    }

    [Theory]
    [InlineData("deactivate")]
    [InlineData("api-key")]
    [InlineData("customBaseURL")]
    [InlineData("customAuthHeader")]
    [InlineData("manual")]
    public async Task LateBackgroundResult_IsDropped(string change)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = 1;
        var host = NewHost();
        using var sut = CreatePlugin(new ListHandler(async request =>
        {
            if (request.Method == HttpMethod.Post)
                return Json("{}", HttpStatusCode.BadRequest);
            if (IsCustom(request))
                return Custom(Volatile.Read(ref first) == 1 ? "late" : "manual");
            // The background refresh is held at its last request, so only the save can drop its result.
            if (Interlocked.Exchange(ref first, 0) == 0)
                return Listed();

            entered.SetResult();
            await release.Task;
            return Listed();
        }), new SteppingClock(s_start));

        await sut.ActivateAsync(host);
        var late = sut.ModelRefreshTask;
        await entered.Task;
        switch (change)
        {
            case "deactivate":
                await sut.DeactivateAsync();
                break;
            case "manual":
                Assert.True((await sut.ValidateAsync())!.IsSuccess);
                break;
            default:
                await sut.SetSettingValueAsync(change, change == "customBaseURL" ? "https://proxy.example.test" : "X-Changed");
                break;
        }

        release.SetResult();
        await late;

        var saved = host.GetSetting<string>("customModelCatalog");
        if (change == "manual")
            Assert.Contains("manual", saved);
        else
            Assert.Null(saved);
    }

    // The delay's timer starts on the refresh's own thread, so the clock moves until it has fired.
    private static async Task AdvancePastSettleDelayAsync(Reson8Plugin sut, SteppingClock clock)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!sut.ModelRefreshTask.IsCompleted && DateTime.UtcNow < deadline)
        {
            clock.Advance(Reson8Plugin.s_connectionSettleDelay);
            await Task.Delay(10);
        }

        Assert.True(sut.ModelRefreshTask.IsCompletedSuccessfully);
    }

    private static Reson8Plugin CreatePlugin(HttpMessageHandler handler, SteppingClock clock) =>
        new(new HttpClient(handler), refreshModelsAutomatically: true, clock);

    private static RefreshTestHost NewHost() => new() { Secrets = { ["api-key"] = "key-a" } };

    private static bool IsCustom(HttpRequestMessage request) =>
        request.RequestUri!.AbsolutePath.EndsWith("/custom-model", StringComparison.Ordinal);

    private static HttpResponseMessage Custom(string id) => Json($$"""[{"id":"{{id}}","name":"{{id}}"}]""");

    private static HttpResponseMessage Listed() =>
        Json("""[{"id":"resonant-1","displayName":"Resonant-1","isDefault":true}]""");

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class ListHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        private readonly ConcurrentQueue<string> _requests = new();

        /// <summary>Path and credential of every request so far.</summary>
        public string[] Requests => [.. _requests];

        // The token is ignored on purpose: a provider's answer can arrive after the refresh was cancelled.
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _requests.Enqueue($"{request.RequestUri!.Host}{request.RequestUri.AbsolutePath} {request.Headers.Authorization?.Parameter}");
            return respond(request);
        }
    }
}
