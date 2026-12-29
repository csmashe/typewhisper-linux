using System.Collections.Concurrent;
using System.Net;
using System.Text;
using TypeWhisper.Plugin.SmallestAi;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class SmallestAiVoiceRefreshTests
{
    private const string VoicesSetting = "speechVoices";
    private const string DateSetting = "speechVoicesFetchedAtUtc";
    private const string StandardList = "api.smallest.ai/waves/v1/lightning-v3.1/get_voices key-a";
    private const string ProList = "api.smallest.ai/waves/v1/lightning-v3.1-pro/get_voices key-a";
    private const string Magnus = "lightning_v3.1:magnus";
    private const string OldPro = "lightning_v3.1_pro:old";
    private static readonly DateTimeOffset s_start = new(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void PublicConstructor_LeavesTheRefreshOffInTests()
    {
        using var sut = new SmallestAiPlugin();
        Assert.False(sut.RefreshesVoicesAutomatically);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(24)]
    [InlineData(-1)]
    public async Task Activation_WithStaleVoices_ReloadsBothPoolsAndKeepsTheSavedVoice(int? hoursAgo)
    {
        var host = HostWithVoices(hoursAgo is { } hours ? s_start - TimeSpan.FromHours(hours) : null);
        host.SetSetting("speechVoice", OldPro);
        var handler = new ListHandler(request => Task.FromResult(Voices(IsPro(request) ? "new" : "magnus")));
        using var sut = CreatePlugin(handler, new SteppingClock(s_start));

        await sut.ActivateAsync(host);
        await sut.VoiceRefreshTask;

        Assert.Equal([StandardList, ProList], handler.Requests);
        Assert.Equal([Magnus, "lightning_v3.1_pro:new"], Ids(sut));
        Assert.Equal(s_start, host.GetSetting<DateTimeOffset?>(DateSetting));
        Assert.Null(sut.SelectedVoiceId);
        Assert.StartsWith("magnus · Lightning;", sut.SettingsSummary);
        Assert.Equal(OldPro, host.GetSetting<string>("speechVoice"));
        Assert.Equal(1, host.CapabilityChanges);
    }

    [Fact]
    public async Task Activation_WithFreshVoices_MakesNoRequest()
    {
        var handler = new ListHandler(_ => Task.FromResult(Voices("new")));
        using var sut = CreatePlugin(handler, new SteppingClock(s_start));

        await sut.ActivateAsync(HostWithVoices(s_start - TimeSpan.FromHours(23)));
        await sut.VoiceRefreshTask;

        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("empty pool")]
    public async Task FailedRefreshOrEmptyPool_KeepsTheVoicesAndTheHourlyCheckRetries(string problem)
    {
        var clock = new SteppingClock(s_start);
        var host = HostWithVoices(null);
        host.SetSetting("speechVoice", OldPro);
        var broken = true;
        using var sut = CreatePlugin(new ListHandler(request => Task.FromResult(
            // ReSharper disable once AccessToModifiedClosure -- the test repairs the provider between refreshes on purpose.
            !broken || !IsPro(request) ? Voices(IsPro(request) ? "old" : "magnus")
            : problem == "failed" ? Json("secret response body", HttpStatusCode.ServiceUnavailable)
            : Json("""{"voices":[]}"""))), clock);

        await sut.ActivateAsync(host);
        await sut.VoiceRefreshTask;

        Assert.Equal([Magnus, OldPro], Ids(sut));
        Assert.Equal(OldPro, sut.SelectedVoiceId);
        Assert.Null(sut.VoicesFetchedAt);
        Assert.Contains(host.Logs, line => line.StartsWith("Smallest AI voice list refresh failed", StringComparison.Ordinal));
        Assert.DoesNotContain(host.Logs, line => line.Contains("secret response body", StringComparison.Ordinal));

        broken = false;
        clock.Advance(TimeSpan.FromHours(1));
        await sut.VoiceRefreshTask;

        Assert.Equal(s_start + TimeSpan.FromHours(1), sut.VoicesFetchedAt);
        await sut.DeactivateAsync();
        Assert.Equal(0, clock.ActiveTimerCount);
    }

    [Fact]
    public async Task EmptyPoolOnTheFirstLoad_IsNotSavedAsTodaysList()
    {
        var host = new RefreshTestHost { Secrets = { ["api-key"] = "key-a" } };
        using var sut = CreatePlugin(
            new ListHandler(request => Task.FromResult(IsPro(request) ? Json("""{"voices":[]}""") : Voices("new"))),
            new SteppingClock(s_start));

        await sut.ActivateAsync(host);
        await sut.VoiceRefreshTask;

        Assert.Equal([Magnus], Ids(sut));
        Assert.Null(sut.VoicesFetchedAt);
    }

    [Fact]
    public async Task FailedDateWrite_KeepsTheNewVoicesAndLeavesThemStale()
    {
        var host = HostWithVoices(null);
        host.FailingSettingKey = DateSetting;
        using var sut = CreatePlugin(
            new ListHandler(request => Task.FromResult(Voices(IsPro(request) ? "new" : "magnus"))), new SteppingClock(s_start));

        await sut.ActivateAsync(host);
        await sut.VoiceRefreshTask;

        Assert.Equal([Magnus, "lightning_v3.1_pro:new"], Ids(sut));
        Assert.Null(sut.VoicesFetchedAt);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 2)]
    public async Task KeyChange_ReloadsOnlyStaleVoices(bool fresh, int requests)
    {
        var host = HostWithVoices(fresh ? s_start : null);
        host.Secrets.Clear();
        var handler = new ListHandler(request => Task.FromResult(Voices(IsPro(request) ? "old" : "magnus")));
        using var sut = CreatePlugin(handler, new SteppingClock(s_start));
        await sut.ActivateAsync(host);
        Assert.Empty(handler.Requests);

        await sut.SetApiKeyAsync("key-a");
        await sut.VoiceRefreshTask;

        Assert.Equal(requests, handler.Requests.Length);
        Assert.Equal([Magnus, OldPro], Ids(sut));
    }

    [Theory]
    [InlineData("deactivate")]
    [InlineData("remove key")]
    [InlineData("manual")]
    public async Task LateBackgroundResult_IsDropped(string change)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = 1;
        var host = HostWithVoices(null);
        using var sut = CreatePlugin(new ListHandler(async request =>
        {
            if (!IsPro(request))
                return Voices(Volatile.Read(ref first) == 1 ? "late" : "manual");
            // The background refresh is held at its last request, so only the save can drop its result.
            if (Interlocked.Exchange(ref first, 0) == 0)
                return Voices("old");

            entered.SetResult();
            await release.Task;
            return Voices("old");
        }), new SteppingClock(s_start));

        await sut.ActivateAsync(host);
        var late = sut.VoiceRefreshTask;
        await entered.Task;
        switch (change)
        {
            case "manual":
                Assert.True((await sut.RefreshVoicesAsync(CancellationToken.None)).IsSuccess);
                break;
            case "remove key":
                await sut.SetApiKeyAsync("");
                break;
            default:
                await sut.DeactivateAsync();
                break;
        }

        release.SetResult();
        await late;

        var saved = host.GetSetting<SmallestAiVoice[]>(VoicesSetting)!.Select(voice => voice.Id);
        Assert.Equal([change == "manual" ? "manual" : "magnus", "old"], saved);
    }

    private static SmallestAiPlugin CreatePlugin(HttpMessageHandler handler, SteppingClock clock) =>
        new(new HttpClient(handler), refreshVoicesAutomatically: true, clock);

    private static RefreshTestHost HostWithVoices(DateTimeOffset? fetchedAt)
    {
        var host = new RefreshTestHost { Secrets = { ["api-key"] = "key-a" } };
        host.SetSetting(VoicesSetting, new[]
        {
            new SmallestAiVoice("magnus", "magnus", "lightning_v3.1", null),
            new SmallestAiVoice("old", "old", "lightning_v3.1_pro", null),
        });
        host.SetSetting(DateSetting, fetchedAt);
        return host;
    }

    private static bool IsPro(HttpRequestMessage request) => request.RequestUri!.AbsolutePath.Contains("-pro", StringComparison.Ordinal);

    private static string[] Ids(SmallestAiPlugin plugin) => plugin.AvailableVoices.Select(voice => voice.Id).ToArray();

    private static HttpResponseMessage Voices(string id) =>
        Json($$"""{"voices":[{"voiceId":"{{id}}","displayName":"{{id}}"}]}""");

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
