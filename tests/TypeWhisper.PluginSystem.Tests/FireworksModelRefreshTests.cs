using System.Collections.Concurrent;
using System.Net;
using System.Text;
using TypeWhisper.Plugin.Fireworks;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class FireworksModelRefreshTests
{
    private const string Setting = "fetchedModels";
    private const string ListA = "api.fireworks.ai/inference/v1/models key-a";
    private const string ListB = "api.fireworks.ai/inference/v1/models key-b";
    private static readonly DateTimeOffset s_start = new(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void PublicConstructor_LeavesTheRefreshOffInTests()
    {
        using var sut = new FireworksPlugin();
        Assert.False(sut.RefreshesModelsAutomatically);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(24)]
    [InlineData(-1)]
    public async Task Activation_WithAStaleCatalog_ReplacesItAndSavesTheDateWithIt(int? hoursAgo)
    {
        var host = HostWithCatalog("old-model", hoursAgo is { } hours ? s_start - TimeSpan.FromHours(hours) : null);
        var handler = new ListHandler(_ => Task.FromResult(Models("new-model")));
        using var sut = CreatePlugin(handler, new SteppingClock(s_start));

        await sut.ActivateAsync(host);
        await sut.CatalogRefreshTask;

        Assert.Equal([ListA], handler.Requests);
        Assert.Equal(["new-model"], Ids(sut));
        var saved = host.GetSetting<FireworksModelCatalog>(Setting)!;
        Assert.Equal(["new-model"], saved.Models);
        Assert.Equal(s_start, saved.FetchedAt);
        Assert.Equal(1, host.CapabilityChanges);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Activation_WithAFreshCatalogOrNoKey_MakesNoRequest(bool configured)
    {
        var host = HostWithCatalog("old-model", s_start - TimeSpan.FromHours(23));
        if (!configured)
            host.Secrets.Clear();
        var handler = new ListHandler(_ => Task.FromResult(Models("new-model")));
        using var sut = CreatePlugin(handler, new SteppingClock(s_start));

        await sut.ActivateAsync(host);
        await sut.CatalogRefreshTask;

        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "secret response body")]
    [InlineData(HttpStatusCode.OK, """{"data":[]}""")]
    public async Task FailedOrEmptyRefresh_KeepsTheCatalogAndTheHourlyCheckRetries(HttpStatusCode status, string body)
    {
        var clock = new SteppingClock(s_start);
        var host = HostWithCatalog("old-model", s_start - TimeSpan.FromDays(2));
        var answer = () => Json(body, status);
        // ReSharper disable once AccessToModifiedClosure -- the test swaps the answer between refreshes on purpose.
        using var sut = CreatePlugin(new ListHandler(_ => Task.FromResult(answer())), clock);

        await sut.ActivateAsync(host);
        await sut.CatalogRefreshTask;

        Assert.Equal(["old-model"], Ids(sut));
        Assert.Equal(s_start - TimeSpan.FromDays(2), host.GetSetting<FireworksModelCatalog>(Setting)!.FetchedAt);
        Assert.Contains(host.Logs, line => line.StartsWith("Fireworks model list refresh failed", StringComparison.Ordinal));
        Assert.DoesNotContain(host.Logs, line => line.Contains("secret response body", StringComparison.Ordinal));

        answer = () => Models("new-model");
        clock.Advance(TimeSpan.FromHours(1));
        await sut.CatalogRefreshTask;

        Assert.Equal(["new-model"], Ids(sut));
        Assert.Equal(s_start + TimeSpan.FromHours(1), sut.CatalogFetchedAt);
    }

    [Fact]
    public async Task HourlyCheck_ReloadsAnAgedCatalogAndStopsOnDeactivation()
    {
        var clock = new SteppingClock(s_start);
        var handler = new ListHandler(_ => Task.FromResult(Models("same-model")));
        using var sut = CreatePlugin(handler, clock);
        var host = HostWithCatalog("same-model", s_start - TimeSpan.FromHours(23.5));

        await sut.ActivateAsync(host);
        Assert.Empty(handler.Requests);
        clock.Advance(TimeSpan.FromHours(1));
        await sut.CatalogRefreshTask;

        Assert.Single(handler.Requests);
        // An unchanged list doesn't make the host rebuild anything.
        Assert.Equal(0, host.CapabilityChanges);

        await sut.DeactivateAsync();
        Assert.Equal(0, clock.ActiveTimerCount);
    }

    [Fact]
    public async Task KeyChange_DropsTheLateResultAndLoadsTheNewKeysCatalog()
    {
        var entered = NewSignal();
        var release = NewSignal();
        var host = new RefreshTestHost { Secrets = { ["apiKey"] = "key-a" } };
        var handler = new ListHandler(async request =>
        {
            if (request.Headers.Authorization!.Parameter != "key-a")
                return Models("model-b");
            entered.SetResult();
            await release.Task;
            return Models("model-a");
        });
        using var sut = CreatePlugin(handler, new SteppingClock(s_start));

        await sut.ActivateAsync(host);
        var late = sut.CatalogRefreshTask;
        await entered.Task;
        await sut.SetApiKeyAsync("key-b");
        await sut.CatalogRefreshTask;
        release.SetResult();
        await late;

        Assert.Equal([ListA, ListB], handler.Requests);
        Assert.Equal(["model-b"], Ids(sut));
        Assert.Equal(["model-b"], host.GetSetting<FireworksModelCatalog>(Setting)!.Models);
    }

    [Fact]
    public async Task KeyRemoval_DropsTheCatalogAndItsDateWithoutARequest()
    {
        var handler = new ListHandler(_ => Task.FromResult(Models("new-model")));
        using var sut = CreatePlugin(handler, new SteppingClock(s_start));
        await sut.ActivateAsync(HostWithCatalog("old-model", s_start));

        await sut.SetApiKeyAsync("");
        await sut.CatalogRefreshTask;

        Assert.Empty(handler.Requests);
        Assert.Null(sut.CatalogFetchedAt);
        Assert.DoesNotContain("old-model", Ids(sut));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateBackgroundResult_IsDroppedAfterDeactivationOrAManualRefresh(bool manual)
    {
        var entered = NewSignal();
        var release = NewSignal();
        var first = 1;
        var host = HostWithCatalog("old-model", null);
        using var sut = CreatePlugin(new ListHandler(async _ =>
        {
            if (Interlocked.Exchange(ref first, 0) == 0)
                return Models("manual-model");
            entered.SetResult();
            await release.Task;
            return Models("late-model");
        }), new SteppingClock(s_start));

        await sut.ActivateAsync(host);
        var late = sut.CatalogRefreshTask;
        await entered.Task;
        if (manual)
            Assert.True((await sut.ValidateAsync())!.IsSuccess);
        else
            await sut.DeactivateAsync();
        release.SetResult();
        await late;

        var saved = host.GetSetting<FireworksModelCatalog>(Setting)!;
        Assert.Equal([manual ? "manual-model" : "old-model"], saved.Models);
        Assert.Equal(manual ? s_start : null, saved.FetchedAt);
    }

    private static FireworksPlugin CreatePlugin(HttpMessageHandler handler, SteppingClock clock) =>
        new(new HttpClient(handler), refreshModelsAutomatically: true, clock);

    private static RefreshTestHost HostWithCatalog(string model, DateTimeOffset? fetchedAt)
    {
        var host = new RefreshTestHost { Secrets = { ["apiKey"] = "key-a" } };
        host.SetSetting(Setting, new FireworksModelCatalog(FireworksPlugin.Fingerprint("key-a"), [model], fetchedAt));
        return host;
    }

    private static string[] Ids(FireworksPlugin plugin) => plugin.SupportedModels.Select(m => m.Id).ToArray();

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static HttpResponseMessage Models(string id) => Json($$"""{"data":[{"id":"{{id}}"}]}""");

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
