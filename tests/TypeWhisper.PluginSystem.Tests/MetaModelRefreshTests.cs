using System.Net;
using TypeWhisper.Plugin.Meta;
using static TypeWhisper.PluginSystem.Tests.ProviderListHandler;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class MetaModelRefreshTests
{
    private const string LlmSetting = "fetchedLlmModels";
    private const string TranscriptionSetting = "fetchedTranscriptionModels";
    private const string DateSetting = "fetchedModelsAtUtc";
    private const string OldLlm = "muse-spark-1.0";
    private const string OldVoice = "muse-voice-transcribe-0.9";
    private const string NewLlm = "muse-spark-1.3";
    private const string NewVoice = "muse-voice-transcribe-1.1";
    private static readonly DateTimeOffset s_start = new(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void PublicConstructor_LeavesTheRefreshOffInTests()
    {
        using var sut = new MetaPlugin();
        Assert.False(sut.RefreshesModelsAutomatically);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(24)]
    [InlineData(-1)]
    public async Task Activation_WithStaleLists_ReplacesThemAndKeepsTheSavedChoices(int? hoursAgo)
    {
        var host = HostWithLists(hoursAgo is { } hours ? s_start - TimeSpan.FromHours(hours) : null);
        host.SetSetting("selectedLlmModel", OldLlm);
        var handler = new ProviderListHandler(_ => Models(NewLlm, "muse-spark-1.2", NewVoice));
        using var sut = CreatePlugin(handler, new SteppingClock(s_start));

        await sut.ActivateAsync(host);
        await sut.ModelRefreshTask;

        Assert.Single(handler.Requests);
        Assert.Equal([NewLlm, "muse-spark-1.2"], sut.SupportedModels.Select(m => m.Id));
        Assert.Equal([NewVoice], sut.TranscriptionModels.Select(m => m.Id));
        Assert.Equal(s_start, host.GetSetting<DateTimeOffset?>(DateSetting));
        Assert.Equal(1, host.CapabilityChanges);
        // The default stands in for a model the list no longer has, but the saved choice stays.
        Assert.Equal("muse-spark-1.2", sut.SelectedLlmModelId);
        await sut.SetSettingValueAsync("selectedLlmModel", "muse-spark-1.2");
        await sut.SetSettingValueAsync("selectedLlmModel", "no-longer-listed");
        Assert.Equal(OldLlm, host.GetSetting<string>("selectedLlmModel"));
        await sut.SetSettingValueAsync("selectedLlmModel", NewLlm);
        Assert.Equal(NewLlm, host.GetSetting<string>("selectedLlmModel"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Activation_WithFreshListsOrNoKey_MakesNoRequest(bool configured)
    {
        var host = HostWithLists(s_start - TimeSpan.FromHours(configured ? 23 : 48));
        if (!configured)
            host.Secrets.Clear();
        var handler = new ProviderListHandler(_ => Models(NewLlm, NewVoice));
        using var sut = CreatePlugin(handler, new SteppingClock(s_start));

        await sut.ActivateAsync(host);
        await sut.ModelRefreshTask;

        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "secret response body")]
    [InlineData(HttpStatusCode.OK, """{"data":[]}""")]
    [InlineData(HttpStatusCode.OK, """{"data":[{"id":"muse-spark-1.3"}]}""")]
    public async Task FailedOrIncompleteRefresh_KeepsBothListsAndTheHourlyCheckRetries(HttpStatusCode status, string body)
    {
        var clock = new SteppingClock(s_start);
        var host = HostWithLists(s_start - TimeSpan.FromDays(2));
        var answer = () => Json(body, status);
        // ReSharper disable once AccessToModifiedClosure -- the test swaps the answer between refreshes on purpose.
        using var sut = CreatePlugin(new ProviderListHandler(_ => answer()), clock);

        await sut.ActivateAsync(host);
        await sut.ModelRefreshTask;

        Assert.Equal([OldLlm], sut.SupportedModels.Select(m => m.Id));
        Assert.Equal([OldVoice], sut.TranscriptionModels.Select(m => m.Id));
        Assert.Equal(s_start - TimeSpan.FromDays(2), host.GetSetting<DateTimeOffset?>(DateSetting));
        Assert.Contains(host.Logs, line => line.StartsWith("Could not refresh Meta model catalog", StringComparison.Ordinal));
        Assert.DoesNotContain(host.Logs, line => line.Contains("secret response body", StringComparison.Ordinal));

        answer = () => Models(NewLlm, NewVoice);
        clock.Advance(TimeSpan.FromHours(1));
        await sut.ModelRefreshTask;

        Assert.Equal([NewLlm], sut.SupportedModels.Select(m => m.Id));
        Assert.Equal(s_start + TimeSpan.FromHours(1), sut.ModelsFetchedAt);
    }

    [Fact]
    public async Task HourlyCheck_ReloadsAgedListsAndStopsOnDeactivation()
    {
        var clock = new SteppingClock(s_start);
        var handler = new ProviderListHandler(_ => Models(OldLlm, OldVoice));
        using var sut = CreatePlugin(handler, clock);
        var host = HostWithLists(s_start - TimeSpan.FromHours(23.5));

        await sut.ActivateAsync(host);
        Assert.Empty(handler.Requests);
        clock.Advance(TimeSpan.FromHours(1));
        await sut.ModelRefreshTask;

        Assert.Single(handler.Requests);
        // Unchanged lists don't make the host rebuild anything.
        Assert.Equal(0, host.CapabilityChanges);
        await sut.DeactivateAsync();
        Assert.Equal(0, clock.ActiveTimerCount);
    }

    [Fact]
    public async Task Dictation_WithASavedModelTheListLacks_UsesTheDefaultUntilItIsListedAgain()
    {
        var clock = new SteppingClock(s_start);
        var host = HostWithLists(null);
        host.SetSetting("selectedModel", OldVoice);
        var answer = (HttpRequestMessage _) => Models(NewLlm, NewVoice);
        // ReSharper disable once AccessToModifiedClosure -- the test swaps the answer between refreshes on purpose.
        using var sut = CreatePlugin(new ProviderListHandler(request => answer(request)), clock);
        await sut.ActivateAsync(host);
        await sut.ModelRefreshTask;
        using var app = new SavedModelManager(sut, OldVoice);

        Assert.Equal(NewVoice, await app.AcquireAsync());
        // An API call with only "engine" loads the default that stands in, which is not a choice.
        Assert.Equal(NewVoice, await app.AcquireInUseAsync());
        Assert.Equal(OldVoice, host.GetSetting<string>("selectedModel"));

        answer = _ => Models(NewLlm, NewVoice, OldVoice);
        clock.Advance(TimeSpan.FromHours(24));
        await sut.ModelRefreshTask;

        Assert.Equal(OldVoice, await app.AcquireAsync());
    }

    [Fact]
    public async Task Dictation_WithOnlyTheAppsSavedModelMissing_KeepsItAsTheChoice()
    {
        var host = HostWithLists(null);
        using var sut = CreatePlugin(new ProviderListHandler(_ => Models(NewLlm, NewVoice)), new SteppingClock(s_start));
        await sut.ActivateAsync(host);
        await sut.ModelRefreshTask;
        using var app = new SavedModelManager(sut, OldVoice);

        Assert.Equal(NewVoice, await app.AcquireAsync());
        Assert.Equal(OldVoice, host.GetSetting<string>("selectedModel"));
    }

    [Fact]
    public async Task KeyChange_DropsTheLateResultAndLoadsTheNewKeysLists()
    {
        var entered = NewSignal();
        var release = NewSignal();
        var host = HostWithLists(null);
        var handler = new ProviderListHandler(async request =>
        {
            if (KeyOf(request) != "key-a")
                return Models("muse-spark-b", "muse-voice-transcribe-b");
            entered.SetResult();
            await release.Task;
            return Models("muse-spark-a", "muse-voice-transcribe-a");
        });
        using var sut = CreatePlugin(handler, new SteppingClock(s_start));

        await sut.ActivateAsync(host);
        var late = sut.ModelRefreshTask;
        await entered.Task;
        await sut.SetApiKeyAsync("key-b");
        await sut.ModelRefreshTask;
        release.SetResult();
        await late;

        Assert.Equal(2, handler.Requests.Length);
        Assert.Equal("muse-spark-b", Assert.Single(host.GetSetting<List<MetaFetchedModel>>(LlmSetting)!).Id);
        Assert.Equal(["muse-voice-transcribe-b"], sut.TranscriptionModels.Select(m => m.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManualRefreshDuringAKeyChange_LeavesNothingOfTheOldKeySaved(bool answeredBeforeTheKeyIsStored)
    {
        var storing = NewSignal();
        var stored = NewSignal();
        var answer = NewSignal();
        var host = HostWithLists(s_start);
        host.BeforeSecretStored = async () =>
        {
            storing.SetResult();
            await stored.Task;
        };
        using var sut = new MetaPlugin(new HttpClient(new ProviderListHandler(async _ =>
        {
            await answer.Task;
            return Models("muse-spark-a", "muse-voice-transcribe-a");
        })), clock: new SteppingClock(s_start));
        await sut.ActivateAsync(host);

        var keyChange = sut.SetApiKeyAsync("key-b");
        await storing.Task;
        var refresh = sut.RefreshAvailableModelsAsync();
        if (answeredBeforeTheKeyIsStored)
        {
            answer.SetResult();
            await refresh;
        }
        stored.SetResult();
        await keyChange;
        answer.TrySetResult();
        await refresh;

        Assert.Equal("key-b", host.Secrets["api-key"]);
        Assert.Empty(host.GetSetting<List<MetaFetchedModel>>(LlmSetting)!);
        Assert.Empty(host.GetSetting<List<MetaFetchedModel>>(TranscriptionSetting)!);
        Assert.Null(host.GetSetting<DateTimeOffset?>(DateSetting));
        Assert.Equal(0, sut.FetchedLlmModelCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateBackgroundResult_IsDroppedAfterDeactivationOrAManualRefresh(bool manual)
    {
        var entered = NewSignal();
        var release = NewSignal();
        var first = 1;
        var host = HostWithLists(null);
        using var sut = CreatePlugin(new ProviderListHandler(async _ =>
        {
            if (Interlocked.Exchange(ref first, 0) == 0)
                return Models("muse-spark-manual", "muse-voice-transcribe-manual");
            entered.SetResult();
            await release.Task;
            return Models("muse-spark-late", "muse-voice-transcribe-late");
        }), new SteppingClock(s_start));

        await sut.ActivateAsync(host);
        var late = sut.ModelRefreshTask;
        await entered.Task;
        if (manual)
            Assert.NotNull(await sut.RefreshAvailableModelsAsync());
        else
            await sut.DeactivateAsync();
        release.SetResult();
        await late;

        Assert.Equal(manual ? "muse-spark-manual" : OldLlm,
            Assert.Single(host.GetSetting<List<MetaFetchedModel>>(LlmSetting)!).Id);
        Assert.Equal(manual ? s_start : null, host.GetSetting<DateTimeOffset?>(DateSetting));
    }

    private static MetaPlugin CreatePlugin(HttpMessageHandler handler, SteppingClock clock) =>
        new(new HttpClient(handler), refreshModelsAutomatically: true, clock: clock);

    private static RefreshTestHost HostWithLists(DateTimeOffset? fetchedAt)
    {
        var host = new RefreshTestHost { Secrets = { ["api-key"] = "key-a" } };
        host.SetSetting(LlmSetting, new List<MetaFetchedModel> { new(OldLlm, null) });
        host.SetSetting(TranscriptionSetting, new List<MetaFetchedModel> { new(OldVoice, null) });
        host.SetSetting(DateSetting, fetchedAt);
        return host;
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
