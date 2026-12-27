using System.Net;
using TypeWhisper.Plugin.Xai;
using static TypeWhisper.PluginSystem.Tests.ProviderListHandler;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class XaiModelRefreshTests
{
    private const string ModelsSetting = "fetchedLlmModels";
    private const string ModelsFetchSetting = "fetchedLlmModelsFetch";
    private const string VoicesSetting = "fetchedVoices";
    private const string VoicesFetchSetting = "fetchedVoicesFetch";
    private const string ModelsA = "/v1/models key-a";
    private const string VoicesA = "/v1/tts/voices key-a";
    private static readonly DateTimeOffset s_start = new(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void PublicConstructor_LeavesTheRefreshOffInTests()
    {
        using var sut = new XaiPlugin();
        Assert.False(sut.RefreshesCatalogsAutomatically);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(24)]
    [InlineData(-1)]
    public async Task Activation_WithStaleLists_ReplacesThemAndKeepsTheSavedChoices(int? hoursAgo)
    {
        DateTimeOffset? fetchedAt = hoursAgo is { } hours ? s_start - TimeSpan.FromHours(hours) : null;
        var host = HostWithLists(fetchedAt, fetchedAt);
        host.SetSetting("selectedLlmModel", "grok-old");
        host.SetSetting("selectedVoice", "old");
        var handler = new ProviderListHandler(Answer("grok-4.3", "eve"));
        using var sut = CreatePlugin(handler, new SteppingClock(s_start));

        await sut.ActivateAsync(host);
        await sut.CatalogRefreshTask;

        Assert.Equal([ModelsA, VoicesA], handler.Requests);
        Assert.Equal(["grok-4.3", "grok-new"], sut.SupportedModels.Select(m => m.Id));
        Assert.Equal(["ara", "eve"], sut.AvailableVoices.Select(v => v.Id));
        var expected = new XaiCatalogFetch(XaiPlugin.Fingerprint("key-a"), s_start);
        Assert.Equal(expected, host.GetSetting<XaiCatalogFetch>(ModelsFetchSetting));
        Assert.Equal(expected, host.GetSetting<XaiCatalogFetch>(VoicesFetchSetting));
        Assert.Equal(1, host.CapabilityChanges);
        // The defaults stand in for entries the lists no longer have, but the saved choices stay.
        Assert.Equal("grok-4.3", sut.SelectedLlmModelId);
        Assert.Equal("eve", sut.SelectedVoiceId);
        await sut.SetSettingValueAsync("selectedLlmModel", "grok-4.3");
        await sut.SetSettingValueAsync("selectedVoice", "eve");
        await sut.SetSettingValueAsync("selectedVoice", "no-longer-listed");
        Assert.Equal("grok-old", host.GetSetting<string>("selectedLlmModel"));
        Assert.Equal("old", host.GetSetting<string>("selectedVoice"));
        await sut.SetSettingValueAsync("selectedVoice", "ara");
        Assert.Equal("ara", host.GetSetting<string>("selectedVoice"));
    }

    [Fact]
    public async Task Activation_LoadsOnlyTheStaleList()
    {
        var handler = new ProviderListHandler(Answer("grok-4.3", "eve"));
        using var sut = CreatePlugin(handler, new SteppingClock(s_start));

        await sut.ActivateAsync(HostWithLists(s_start - TimeSpan.FromHours(1), s_start - TimeSpan.FromDays(2)));
        await sut.CatalogRefreshTask;

        Assert.Equal([VoicesA], handler.Requests);
        Assert.Equal(["grok-old"], sut.SupportedModels.Select(m => m.Id));
        Assert.Equal(s_start - TimeSpan.FromHours(1), sut.LlmModelsFetchedAt);
        Assert.Equal(s_start, sut.VoicesFetchedAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Activation_WithFreshListsOrNoKey_MakesNoRequest(bool configured)
    {
        var host = HostWithLists(s_start - TimeSpan.FromHours(23), s_start - TimeSpan.FromHours(23));
        if (!configured)
            host.Secrets.Clear();
        var handler = new ProviderListHandler(Answer("grok-4.3", "eve"));
        using var sut = CreatePlugin(handler, new SteppingClock(s_start));

        await sut.ActivateAsync(host);
        await sut.CatalogRefreshTask;

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Activation_IgnoresListsFetchedWithAnotherKey()
    {
        var host = HostWithLists(s_start, s_start);
        host.Secrets["api-key"] = "key-b";
        using var sut = new XaiPlugin(new HttpClient(new ProviderListHandler(Answer("grok-4.3", "eve"))));

        await sut.ActivateAsync(host);

        Assert.DoesNotContain("grok-old", sut.SupportedModels.Select(m => m.Id));
        Assert.DoesNotContain("old", sut.AvailableVoices.Select(v => v.Id));
        Assert.Null(sut.LlmModelsFetchedAt);
        Assert.Null(sut.VoicesFetchedAt);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "secret response body")]
    [InlineData(HttpStatusCode.OK, "{}")]
    public async Task FailedOrEmptyRefresh_KeepsTheListsAndTheHourlyCheckRetries(HttpStatusCode status, string body)
    {
        var clock = new SteppingClock(s_start);
        var old = s_start - TimeSpan.FromDays(2);
        var host = HostWithLists(old, old);
        Func<HttpRequestMessage, HttpResponseMessage> answer = _ => Json(body, status);
        // ReSharper disable once AccessToModifiedClosure -- the test swaps the answer between refreshes on purpose.
        using var sut = CreatePlugin(new ProviderListHandler(request => answer(request)), clock);

        await sut.ActivateAsync(host);
        await sut.CatalogRefreshTask;

        Assert.Equal(["grok-old"], sut.SupportedModels.Select(m => m.Id));
        Assert.Equal(old, host.GetSetting<XaiCatalogFetch>(ModelsFetchSetting)!.FetchedAt);
        Assert.Equal(old, host.GetSetting<XaiCatalogFetch>(VoicesFetchSetting)!.FetchedAt);
        Assert.Contains(host.Logs, line => line.StartsWith("xAI model and voice list refresh failed", StringComparison.Ordinal));
        Assert.DoesNotContain(host.Logs, line => line.Contains("secret response body", StringComparison.Ordinal));

        answer = Answer("grok-4.3", "eve");
        clock.Advance(TimeSpan.FromHours(1));
        await sut.CatalogRefreshTask;

        Assert.Equal(s_start + TimeSpan.FromHours(1), sut.LlmModelsFetchedAt);
        Assert.Equal(s_start + TimeSpan.FromHours(1), sut.VoicesFetchedAt);
        await sut.DeactivateAsync();
        Assert.Equal(0, clock.ActiveTimerCount);
    }

    [Fact]
    public async Task KeyChange_DropsTheLateResultAndLoadsTheNewKeysLists()
    {
        var entered = NewSignal();
        var release = NewSignal();
        var host = HostWithLists(null, null);
        var handler = new ProviderListHandler(async request =>
        {
            if (KeyOf(request) != "key-a")
                return Answer("grok-b", "voice-b")(request);
            entered.TrySetResult();
            await release.Task;
            return Answer("grok-a", "voice-a")(request);
        });
        using var sut = CreatePlugin(handler, new SteppingClock(s_start));

        await sut.ActivateAsync(host);
        var late = sut.CatalogRefreshTask;
        await entered.Task;
        await sut.SetApiKeyAsync("key-b");
        await sut.CatalogRefreshTask;
        release.SetResult();
        await late;

        Assert.Contains("grok-b", sut.SupportedModels.Select(m => m.Id));
        Assert.DoesNotContain("grok-a", host.GetSetting<List<XaiFetchedModel>>(ModelsSetting)!.Select(m => m.Id));
        Assert.Contains("voice-b", host.GetSetting<List<XaiFetchedVoice>>(VoicesSetting)!.Select(v => v.VoiceId));
        Assert.Equal(XaiPlugin.Fingerprint("key-b"), host.GetSetting<XaiCatalogFetch>(VoicesFetchSetting)!.Owner);
    }

    [Fact]
    public async Task Validate_DropsListsFetchedWithTheOldKey()
    {
        var entered = NewSignal();
        var release = NewSignal();
        var host = HostWithLists(s_start, s_start);
        using var sut = new XaiPlugin(new HttpClient(new ProviderListHandler(async request =>
        {
            // ReSharper disable once InvertIf -- inverting would duplicate the return.
            if (request.RequestUri!.AbsolutePath.EndsWith("/voices", StringComparison.Ordinal))
            {
                entered.SetResult();
                await release.Task;
            }
            return Answer("grok-a", "voice-a")(request);
        })), clock: new SteppingClock(s_start));
        await sut.ActivateAsync(host);

        var validation = sut.ValidateAsync();
        await entered.Task;
        await sut.SetApiKeyAsync("key-b");
        release.SetResult();
        await validation;

        Assert.Empty(host.GetSetting<List<XaiFetchedModel>>(ModelsSetting)!);
        Assert.Empty(host.GetSetting<List<XaiFetchedVoice>>(VoicesSetting)!);
        Assert.Null(sut.LlmModelsFetchedAt);
        Assert.DoesNotContain("voice-a", sut.AvailableVoices.Select(v => v.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateBackgroundResult_IsDroppedAfterDeactivationOrAManualRefresh(bool manual)
    {
        var entered = NewSignal();
        var release = NewSignal();
        var first = 1;
        var host = HostWithLists(null, null);
        using var sut = CreatePlugin(new ProviderListHandler(async request =>
        {
            if (Interlocked.Exchange(ref first, 0) == 0)
                return Answer("grok-manual", "voice-manual")(request);
            entered.SetResult();
            await release.Task;
            return Answer("grok-late", "voice-late")(request);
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

        var saved = host.GetSetting<List<XaiFetchedModel>>(ModelsSetting)!.Select(m => m.Id).ToArray();
        Assert.Contains(manual ? "grok-manual" : "grok-old", saved);
        Assert.DoesNotContain("grok-late", saved);
    }

    [Fact]
    public async Task FailedWrite_StillNotifiesTheHostOnceTheRetrySucceeds()
    {
        var clock = new SteppingClock(s_start);
        var host = HostWithLists(null, null);
        // Only the models change, so the retry has nothing else to notify the host about.
        host.SetSetting(VoicesSetting, new List<XaiFetchedVoice> { new("ara", null, null), new("eve", null, null) });
        host.FailingSettingKey = VoicesFetchSetting;
        using var sut = CreatePlugin(new ProviderListHandler(Answer("grok-4.3", "eve")), clock);
        await sut.ActivateAsync(host);
        await sut.CatalogRefreshTask;
        Assert.Equal(0, host.CapabilityChanges);

        host.FailingSettingKey = null;
        clock.Advance(TimeSpan.FromHours(1));
        await sut.CatalogRefreshTask;

        Assert.Equal(1, host.CapabilityChanges);
        Assert.Equal(["grok-4.3", "grok-new"], sut.SupportedModels.Select(m => m.Id));
        Assert.Equal(["ara", "eve"], sut.AvailableVoices.Select(v => v.Id));
    }

    [Fact]
    public async Task KeyChange_SurvivesDeactivationWhileTheKeyIsStored()
    {
        var host = HostWithLists(s_start, s_start);
        using var sut = CreatePlugin(new ProviderListHandler(Answer("grok-4.3", "eve")), new SteppingClock(s_start));
        await sut.ActivateAsync(host);
        host.BeforeSecretStored = sut.DeactivateAsync;

        await sut.SetApiKeyAsync("key-b");

        Assert.Equal("key-b", host.Secrets["api-key"]);
        Assert.Equal(0, host.CapabilityChanges);
    }

    private static Func<HttpRequestMessage, HttpResponseMessage> Answer(string model, string voice) => request =>
        request.RequestUri!.AbsolutePath.EndsWith("/voices", StringComparison.Ordinal)
            ? Json($$"""{"voices":[{"voice_id":"{{voice}}"},{"voice_id":"ara"}]}""")
            : Models("grok-new", model);

    private static XaiPlugin CreatePlugin(HttpMessageHandler handler, SteppingClock clock) =>
        new(new HttpClient(handler), refreshCatalogsAutomatically: true, clock);

    // A missing date leaves out the whole fetch record, like a list saved before 1.3.0.
    private static RefreshTestHost HostWithLists(DateTimeOffset? modelsAt, DateTimeOffset? voicesAt)
    {
        var host = new RefreshTestHost { Secrets = { ["api-key"] = "key-a" } };
        host.SetSetting(ModelsSetting, new List<XaiFetchedModel> { new("grok-old", null) });
        host.SetSetting(VoicesSetting, new List<XaiFetchedVoice> { new("old", null, null) });
        if (modelsAt is { } models)
            host.SetSetting(ModelsFetchSetting, new XaiCatalogFetch(XaiPlugin.Fingerprint("key-a"), models));
        if (voicesAt is { } voices)
            host.SetSetting(VoicesFetchSetting, new XaiCatalogFetch(XaiPlugin.Fingerprint("key-a"), voices));
        return host;
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
