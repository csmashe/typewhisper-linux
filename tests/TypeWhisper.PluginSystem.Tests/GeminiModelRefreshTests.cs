using System.Net;
using System.Text;
using System.Text.Json;
using TypeWhisper.Plugin.Gemini;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginSystem.Tests;

public class GeminiModelRefreshTests
{
    private const string FetchedAtSetting = "modelCatalogFetchedAtUtc";
    private const string LlmCatalogPath = "/v1beta/openai/models";
    private const string NativeCatalogPath = "/v1beta/models";
    private static readonly DateTimeOffset s_start = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Activation_WithoutAFetchDate_LoadsBothListsAndRecordsTheDate()
    {
        var clock = new SteppingClock(s_start);
        var handler = new CatalogHandler();
        var host = new RefreshTestHost { Secrets = { ["api-key"] = "key-a" } };
        using var sut = CreatePlugin(handler, clock);

        await sut.ActivateAsync(host);
        await sut.ModelCatalogRefreshTask;

        Assert.Equal([LlmCatalogPath, NativeCatalogPath], handler.Paths);
        Assert.Equal("gemini-a-flash", Assert.Single(sut.FetchedLlmModels).Id);
        Assert.Equal("gemini-3.6-transcribe", Assert.Single(sut.FetchedTranscriptionModels).Id);
        Assert.Equal(s_start, sut.ModelCatalogFetchedAt);
        Assert.Equal(s_start, host.GetSetting<DateTimeOffset?>(FetchedAtSetting));
    }

    [Fact]
    public async Task Activation_WithAListFromToday_MakesNoRequest()
    {
        var clock = new SteppingClock(s_start);
        var handler = new CatalogHandler();
        var host = new RefreshTestHost { Secrets = { ["api-key"] = "key-a" } };
        host.SetSetting<DateTimeOffset?>(FetchedAtSetting, s_start - TimeSpan.FromHours(23));
        using var sut = CreatePlugin(handler, clock);

        await sut.ActivateAsync(host);
        await sut.ModelCatalogRefreshTask;

        Assert.Empty(handler.Paths);
    }

    [Theory]
    [InlineData(24)]
    [InlineData(-1)]
    public async Task Activation_WithADayOldOrFutureDate_ReloadsTheLists(int hoursAgo)
    {
        var clock = new SteppingClock(s_start);
        var handler = new CatalogHandler();
        var host = new RefreshTestHost { Secrets = { ["api-key"] = "key-a" } };
        host.SetSetting<DateTimeOffset?>(FetchedAtSetting, s_start - TimeSpan.FromHours(hoursAgo));
        using var sut = CreatePlugin(handler, clock);

        await sut.ActivateAsync(host);
        await sut.ModelCatalogRefreshTask;

        Assert.Equal([LlmCatalogPath, NativeCatalogPath], handler.Paths);
        Assert.Equal(s_start, sut.ModelCatalogFetchedAt);
    }

    [Fact]
    public async Task Activation_WithoutAKey_MakesNoRequest()
    {
        var handler = new CatalogHandler();
        var host = new RefreshTestHost();
        using var sut = CreatePlugin(handler, new SteppingClock(s_start));

        await sut.ActivateAsync(host);
        await sut.ModelCatalogRefreshTask;

        Assert.Empty(handler.Paths);
    }

    [Fact]
    public async Task FailedRefresh_KeepsTheListAndTheHourlyCheckRetries()
    {
        var clock = new SteppingClock(s_start);
        var handler = new CatalogHandler { Status = HttpStatusCode.ServiceUnavailable };
        var host = new RefreshTestHost { Secrets = { ["api-key"] = "key-a" } };
        var savedAt = s_start - TimeSpan.FromDays(2);
        host.SetSetting("fetchedLlmModels.v2", new List<GeminiFetchedModel> { new("gemini-old-flash", null) });
        host.SetSetting<DateTimeOffset?>(FetchedAtSetting, savedAt);
        using var sut = CreatePlugin(handler, clock);

        await sut.ActivateAsync(host);
        await sut.ModelCatalogRefreshTask;

        Assert.Equal("gemini-old-flash", Assert.Single(sut.FetchedLlmModels).Id);
        Assert.Equal(savedAt, sut.ModelCatalogFetchedAt);
        Assert.Equal(savedAt, host.GetSetting<DateTimeOffset?>(FetchedAtSetting));

        handler.Status = HttpStatusCode.OK;
        clock.Advance(TimeSpan.FromHours(1));
        await sut.ModelCatalogRefreshTask;

        Assert.Equal("gemini-a-flash", Assert.Single(sut.FetchedLlmModels).Id);
        Assert.Equal(s_start + TimeSpan.FromHours(1), sut.ModelCatalogFetchedAt);
    }

    [Fact]
    public async Task OneListFailing_KeepsTheOldDateSoTheNextCheckLoadsBothAgain()
    {
        var clock = new SteppingClock(s_start);
        var handler = new CatalogHandler { FailingPath = NativeCatalogPath };
        var host = new RefreshTestHost { Secrets = { ["api-key"] = "key-a" } };
        using var sut = CreatePlugin(handler, clock);

        await sut.ActivateAsync(host);
        await sut.ModelCatalogRefreshTask;

        Assert.Equal("gemini-a-flash", Assert.Single(sut.FetchedLlmModels).Id);
        Assert.Empty(sut.FetchedTranscriptionModels);
        Assert.Null(sut.ModelCatalogFetchedAt);
    }

    [Fact]
    public async Task HourlyCheck_ReloadsAListThatAgedWhileActive_AndStopsOnDeactivation()
    {
        var clock = new SteppingClock(s_start);
        var handler = new CatalogHandler();
        var host = new RefreshTestHost { Secrets = { ["api-key"] = "key-a" } };
        host.SetSetting<DateTimeOffset?>(FetchedAtSetting, s_start - TimeSpan.FromHours(23.5));
        using var sut = CreatePlugin(handler, clock);

        await sut.ActivateAsync(host);
        await sut.ModelCatalogRefreshTask;
        Assert.Empty(handler.Paths);
        Assert.Equal(1, clock.ActiveTimerCount);

        clock.Advance(TimeSpan.FromHours(1));
        await sut.ModelCatalogRefreshTask;
        Assert.Equal([LlmCatalogPath, NativeCatalogPath], handler.Paths);

        await sut.DeactivateAsync();
        Assert.Equal(0, clock.ActiveTimerCount);
    }

    [Fact]
    public async Task KeyChange_DropsTheOldKeysLateListAndLoadsTheNewKeysList()
    {
        var clock = new SteppingClock(s_start);
        var handler = new CatalogHandler { BlockedKey = "key-a" };
        var host = new RefreshTestHost { Secrets = { ["api-key"] = "key-a" } };
        using var sut = CreatePlugin(handler, clock);

        await sut.ActivateAsync(host);
        var firstRefresh = sut.ModelCatalogRefreshTask;
        await handler.BlockedRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await sut.SetApiKeyAsync("key-b");
        await sut.ModelCatalogRefreshTask;
        handler.ReleaseBlockedRequest();
        await firstRefresh;

        Assert.Equal("gemini-b-flash", Assert.Single(sut.FetchedLlmModels).Id);
        Assert.Equal(s_start, sut.ModelCatalogFetchedAt);
    }

    [Fact]
    public async Task KeyChange_ClearsTheFetchDateButKeepsTheSavedTranscriptionModel()
    {
        var clock = new SteppingClock(s_start);
        var handler = new CatalogHandler();
        var host = new RefreshTestHost { Secrets = { ["api-key"] = "key-a" } };
        using var sut = CreatePlugin(handler, clock, refreshAutomatically: false);
        await sut.ActivateAsync(host);
        await sut.RefreshModelCatalogAsync();
        sut.SelectModel("gemini-3.6-transcribe");

        await sut.SetApiKeyAsync("key-b");

        Assert.Null(sut.ModelCatalogFetchedAt);
        Assert.Null(host.GetSetting<DateTimeOffset?>(FetchedAtSetting));
        Assert.Empty(sut.FetchedTranscriptionModels);
        Assert.Equal("gemini-3.6-transcribe", host.GetSetting<string>("selectedTranscriptionModel"));
    }

    [Fact]
    public async Task Deactivation_DropsAListThatArrivesLate()
    {
        var clock = new SteppingClock(s_start);
        var handler = new CatalogHandler { BlockedKey = "key-a" };
        var host = new RefreshTestHost { Secrets = { ["api-key"] = "key-a" } };
        using var sut = CreatePlugin(handler, clock);

        await sut.ActivateAsync(host);
        var refresh = sut.ModelCatalogRefreshTask;
        await handler.BlockedRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await sut.DeactivateAsync();
        handler.ReleaseBlockedRequest();
        await refresh;

        Assert.Empty(sut.FetchedLlmModels);
        Assert.Null(sut.ModelCatalogFetchedAt);
        Assert.Null(host.GetSetting<DateTimeOffset?>(FetchedAtSetting));
    }

    [Fact]
    public async Task RefreshModelsButton_RecordsTheFetchDate()
    {
        var clock = new SteppingClock(s_start);
        var handler = new CatalogHandler();
        var host = new RefreshTestHost { Secrets = { ["api-key"] = "key-a" } };
        using var sut = CreatePlugin(handler, clock, refreshAutomatically: false);
        await sut.ActivateAsync(host);

        await sut.RefreshModelCatalogAsync();

        Assert.Equal(s_start, sut.ModelCatalogFetchedAt);
        Assert.Equal(s_start, host.GetSetting<DateTimeOffset?>(FetchedAtSetting));
    }

    [Fact]
    public async Task BackgroundRefresh_KeepsTheSavedTranscriptionModelTheListLacks()
    {
        var clock = new SteppingClock(s_start);
        var handler = new CatalogHandler();
        var host = new RefreshTestHost { Secrets = { ["api-key"] = "key-a" } };
        host.SetSetting("selectedTranscriptionModel", "gemini-3.1-transcribe");
        using var sut = CreatePlugin(handler, clock);

        await sut.ActivateAsync(host);
        await sut.ModelCatalogRefreshTask;

        Assert.Equal("gemini-3.6-transcribe", sut.SelectedModelId);
        Assert.Equal("gemini-3.1-transcribe", host.GetSetting<string>("selectedTranscriptionModel"));
    }

    [Fact]
    public async Task Dictation_WithASavedModelTheListLacks_UsesTheDefaultUntilItIsListedAgain()
    {
        var host = new RefreshTestHost { Secrets = { ["api-key"] = "key-a" } };
        host.SetSetting("selectedTranscriptionModel", "gemini-3.1-transcribe");
        using var sut = CreatePlugin(new CatalogHandler(), new SteppingClock(s_start));
        await sut.ActivateAsync(host);
        await sut.ModelCatalogRefreshTask;
        using var app = new SavedModelManager(sut, "gemini-3.1-transcribe");

        Assert.Equal("gemini-3.6-transcribe", await app.AcquireAsync());
        Assert.True(app.Models.ActiveEngineSelectionIsCurrent);
        Assert.Equal("gemini-3.1-transcribe", host.GetSetting<string>("selectedTranscriptionModel"));

        await sut.SetFetchedTranscriptionModelsAsync(
        [
            new GeminiFetchedTranscriptionModel("gemini-3.6-transcribe", null, null),
            new GeminiFetchedTranscriptionModel("gemini-3.1-transcribe", null, "gemini-3.1-transcribe-live"),
        ]);

        Assert.False(app.Models.ActiveEngineSelectionIsCurrent);
        Assert.Equal("gemini-3.1-transcribe", await app.AcquireAsync());
        Assert.True(sut.SupportsStreaming);
    }

    [Fact]
    public async Task Dictation_WithOnlyTheAppsSavedModelMissing_KeepsItAsTheChoice()
    {
        var host = new RefreshTestHost { Secrets = { ["api-key"] = "key-a" } };
        using var sut = CreatePlugin(new CatalogHandler(), new SteppingClock(s_start));
        await sut.ActivateAsync(host);
        await sut.ModelCatalogRefreshTask;
        using var app = new SavedModelManager(sut, "gemini-3.1-transcribe");

        Assert.Equal("gemini-3.6-transcribe", await app.AcquireAsync());
        Assert.Equal("gemini-3.1-transcribe", host.GetSetting<string>("selectedTranscriptionModel"));
    }

    [Fact]
    public async Task LoadingTheStandIn_DoesNotSaveItOverTheChoice()
    {
        var host = new RefreshTestHost { Secrets = { ["api-key"] = "key-a" } };
        host.SetSetting("selectedTranscriptionModel", "gemini-3.1-transcribe");
        using var sut = CreatePlugin(new CatalogHandler(), new SteppingClock(s_start));
        await sut.ActivateAsync(host);
        await sut.ModelCatalogRefreshTask;
        using var app = new SavedModelManager(sut, "gemini-3.1-transcribe");

        Assert.Equal("gemini-3.6-transcribe", await app.AcquireInUseAsync());

        Assert.Equal("gemini-3.1-transcribe", host.GetSetting<string>("selectedTranscriptionModel"));
    }

    [Fact]
    public async Task BackgroundRefresh_KeepsTheSavedTextModelTheListLacks()
    {
        var host = new RefreshTestHost { Secrets = { ["api-key"] = "key-a" } };
        host.SetSetting("selectedLLMModel", "gemini-2.5-pro");
        using var sut = CreatePlugin(new CatalogHandler(), new SteppingClock(s_start));

        await sut.ActivateAsync(host);
        await sut.ModelCatalogRefreshTask;

        Assert.Equal("gemini-a-flash", sut.SupportedModels[0].Id);
        Assert.Equal("gemini-a-flash", await sut.GetSettingValueAsync("selectedLLMModel"));
        // The settings pane saves the shown model back.
        await sut.SetSettingValueAsync("selectedLLMModel", "gemini-a-flash");
        Assert.Equal("gemini-2.5-pro", host.GetSetting<string>("selectedLLMModel"));

        await sut.SetFetchedLlmModelsAsync(
            [new GeminiFetchedModel("gemini-a-flash", null), new GeminiFetchedModel("gemini-2.5-pro", null)]);
        Assert.Equal("gemini-2.5-pro", sut.SupportedModels[0].Id);
    }

    [Fact]
    public void PublicConstructor_LeavesTheRefreshOffInTestProcesses()
    {
        // The test project sets the switch, so a plugin built like the app builds it stays offline.
        Assert.True(AppContext.TryGetSwitch("TypeWhisper.Plugins.DisableAutomaticModelRefresh", out var disabled));
        Assert.True(disabled);
    }

    [Fact]
    public void PublicConstructor_BuildsAPluginWithTheRefreshOff()
    {
        using var sut = new GeminiPlugin();

        Assert.False(sut.RefreshesModelsAutomatically);
    }

    [Fact]
    public async Task Validation_WhenTheDateCannotBeSaved_StillSucceedsAndKeepsTheLists()
    {
        var handler = new CatalogHandler();
        var host = new RefreshTestHost { Secrets = { ["api-key"] = "key-a" }, FailingSettingKey = FetchedAtSetting };
        using var sut = CreatePlugin(handler, new SteppingClock(s_start), refreshAutomatically: false);
        await sut.ActivateAsync(host);

        var result = await sut.ValidateAsync();

        Assert.True(result?.IsSuccess);
        Assert.Equal("gemini-a-flash", Assert.Single(sut.FetchedLlmModels).Id);
        Assert.Equal("gemini-3.6-transcribe", Assert.Single(sut.FetchedTranscriptionModels).Id);
        Assert.Null(sut.ModelCatalogFetchedAt);
    }

    private static GeminiPlugin CreatePlugin(
        CatalogHandler handler, SteppingClock clock, bool refreshAutomatically = true) =>
        new(new HttpClient(handler), refreshModelsAutomatically: refreshAutomatically, clock: clock);

    /// <summary>
    ///     Answers both Gemini model lists for the key in the request. A request made with
    ///     <see cref="BlockedKey" /> waits until the test releases it, ignoring cancellation, so the
    ///     plugin receives its list after the test changed something.
    /// </summary>
    private sealed class CatalogHandler : HttpMessageHandler
    {
        private readonly Lock _gate = new();
        private readonly List<string> _paths = [];
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public string? FailingPath { get; init; }
        public string? BlockedKey { get; init; }
        public TaskCompletionSource BlockedRequestStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<string> Paths
        {
            get
            {
                lock (_gate)
                    return _paths.ToArray();
            }
        }

        public void ReleaseBlockedRequest() => _release.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (_gate)
                _paths.Add(path);

            var key = KeyOf(request);
            if (key == BlockedKey)
            {
                BlockedRequestStarted.TrySetResult();
                await _release.Task;
            }

            if (Status != HttpStatusCode.OK || path == FailingPath)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

            var account = key == "key-b" ? "b" : "a";
            return path == LlmCatalogPath
                ? Json($$"""{"data":[{"id":"gemini-{{account}}-flash"}]}""")
                : Json("""{"models":[{"name":"models/gemini-3.6-transcribe"}]}""");
        }

        private static string? KeyOf(HttpRequestMessage request)
        {
            return request.Headers.TryGetValues("x-goog-api-key", out var values)
                ? values.FirstOrDefault()
                : request.Headers.Authorization?.Parameter;
        }

        private static HttpResponseMessage Json(string json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    // Thread-safe: the background refresh writes settings and logs from the thread pool.
    private sealed class RefreshTestHost : IPluginHostServices
    {
        private static readonly JsonSerializerOptions s_jsonOptions = new() { PropertyNameCaseInsensitive = true };
        private readonly Lock _gate = new();
        private readonly Dictionary<string, JsonElement> _settings = [];

        public Dictionary<string, string?> Secrets { get; } = [];
        public string? FailingSettingKey { get; init; }

        public Task StoreSecretAsync(string key, string value)
        {
            lock (_gate)
                Secrets[key] = value;
            return Task.CompletedTask;
        }

        public Task<string?> LoadSecretAsync(string key)
        {
            lock (_gate)
                return Task.FromResult(Secrets.GetValueOrDefault(key));
        }

        public Task DeleteSecretAsync(string key)
        {
            lock (_gate)
                Secrets.Remove(key);
            return Task.CompletedTask;
        }

        public T? GetSetting<T>(string key)
        {
            lock (_gate)
                return _settings.TryGetValue(key, out var value) ? value.Deserialize<T>(s_jsonOptions) : default;
        }

        public void SetSetting<T>(string key, T value)
        {
            if (key == FailingSettingKey)
                throw new IOException("The settings file could not be written.");

            lock (_gate)
                _settings[key] = JsonSerializer.SerializeToElement(value, s_jsonOptions);
        }

        public string PluginDataDirectory => Path.GetTempPath();
        public string? ActiveAppProcessName => null;
        public string? ActiveAppName => null;
        public IPluginEventBus EventBus { get; } = new NoEventBus();
        public IReadOnlyList<string> AvailableProfileNames => [];
        public void Log(PluginLogLevel level, string message) { }
        public void NotifyCapabilitiesChanged() { }
        public IPluginLocalization Localization { get; } = new KeyLocalization();
    }

    private sealed class KeyLocalization : IPluginLocalization
    {
        public string CurrentLanguage => "en";
        public IReadOnlyList<string> AvailableLanguages => ["en"];
        public string GetString(string key) => key;
        public string GetString(string key, params object[] args) => key;
    }

    private sealed class NoEventBus : IPluginEventBus
    {
        public void Publish<T>(T pluginEvent) where T : PluginEvent { }

        public IDisposable Subscribe<T>(Func<T, Task> handler) where T : PluginEvent => new NoSubscription();
    }

    private sealed class NoSubscription : IDisposable
    {
        public void Dispose() { }
    }
}
