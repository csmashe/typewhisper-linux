using System.Net;
using System.Text;
using System.Text.Json;
using Moq;
using TypeWhisper.Plugin.Cerebras;
using TypeWhisper.Plugin.Claude;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class ClaudeModelRefreshTests : ModelRefreshTests
{
    protected override string KeyPrefix => "sk-ant-";

    protected override Subject Create(HttpMessageHandler handler, TimeProvider clock)
    {
        var plugin = new ClaudePlugin(new HttpClient(handler), refreshModelsAutomatically: true, clock);
        return new Subject(plugin, plugin, () => plugin.ModelRefreshTask, () => plugin.ModelsFetchedAt);
    }

    protected override void SaveList(RefreshHost host, string key, string model, DateTimeOffset? fetchedAt)
    {
        host.SetSetting("fetchedModels", new List<ClaudeModel> { new(model, null) });
        host.SetSetting("modelsFetchedAtUtc", fetchedAt);
    }

    [Fact]
    public async Task Activation_WithAMalformedKey_StaysOffline()
    {
        var handler = new CatalogHandler();
        var host = new RefreshHost { Secrets = { ["api-key"] = "not-an-anthropic-key" } };
        using var sut = Create(handler, new SteppingClock(Start));

        await sut.Plugin.ActivateAsync(host.Object);
        await sut.Refresh;

        Assert.Empty(handler.Keys);
    }

    [Fact]
    public void UnlistedModel_IsSentAsSaved()
    {
        using var sut = Create(new CatalogHandler(), new SteppingClock(Start));

        Assert.Equal("claude-haiku-4-5", sut.Plugin.ModelForUnlistedSelection("claude-haiku-4-5"));
    }
}

public sealed class CerebrasModelRefreshTests : ModelRefreshTests
{
    protected override string KeyPrefix => "csk-";

    protected override Subject Create(HttpMessageHandler handler, TimeProvider clock)
    {
        var plugin = new CerebrasPlugin(new HttpClient(handler), refreshModelsAutomatically: true, clock);
        return new Subject(plugin, plugin, () => plugin.ModelRefreshTask, () => plugin.ModelsFetchedAt);
    }

    protected override void SaveList(RefreshHost host, string key, string model, DateTimeOffset? fetchedAt) =>
        host.SetSetting("fetchedModels", new CerebrasModelCatalog(CerebrasPlugin.Fingerprint(key), [model], fetchedAt));

    [Theory]
    [InlineData("a-model,qwen-3.8-27b,gpt-oss-120b", "gpt-oss-120b")]
    [InlineData("a-model,qwen-3.8-27b", "qwen-3.8-27b")]
    [InlineData("b-model,a-model", "a-model")]
    public async Task UnlistedModel_FallsBackInOrder(string listed, string expected)
    {
        var handler = new CatalogHandler { ModelsFor = _ => listed.Split(',') };
        var host = new RefreshHost { Secrets = { ["api-key"] = KeyPrefix + "a" } };
        using var sut = Create(handler, new SteppingClock(Start));

        await sut.Plugin.ActivateAsync(host.Object);
        await sut.Refresh;

        Assert.Equal(expected, sut.Plugin.ModelForUnlistedSelection("retired-model"));
    }
}

/// <summary>The daily refresh behaves the same in both plugins.</summary>
public abstract class ModelRefreshTests
{
    protected static readonly DateTimeOffset Start = new(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);

    protected abstract string KeyPrefix { get; }
    protected abstract Subject Create(HttpMessageHandler handler, TimeProvider clock);
    protected abstract void SaveList(RefreshHost host, string key, string model, DateTimeOffset? fetchedAt);

    private string KeyA => KeyPrefix + "a";
    private string KeyB => KeyPrefix + "b";

    [Theory]
    [InlineData(null, true)]
    [InlineData(24, true)]
    [InlineData(-1, true)]
    [InlineData(23, false)]
    public async Task Activation_ReloadsOnlyAStaleList(int? hoursAgo, bool reloads)
    {
        var handler = new CatalogHandler();
        var host = HostWithList(hoursAgo is { } hours ? Start - TimeSpan.FromHours(hours) : null);
        using var sut = Create(handler, new SteppingClock(Start));

        await sut.Plugin.ActivateAsync(host.Object);
        await sut.Refresh;

        Assert.Equal(reloads ? 1 : 0, handler.Keys.Count);
        Assert.Equal(reloads ? $"model-{KeyA}" : "saved-model", Assert.Single(sut.Models));
        Assert.Equal(reloads ? 1 : 0, host.CapabilityChanges);
        if (!reloads)
            return;

        // The date is saved with the list, so a restart the same day stays offline.
        Assert.Equal(Start, sut.FetchedAt);
        using var restarted = Create(handler, new SteppingClock(Start));
        await restarted.Plugin.ActivateAsync(host.Object);
        await restarted.Refresh;
        Assert.Single(handler.Keys);
        Assert.Equal($"model-{KeyA}", Assert.Single(restarted.Models));
    }

    [Fact]
    public async Task Activation_WithoutAKey_StaysOffline()
    {
        var handler = new CatalogHandler();
        using var sut = Create(handler, new SteppingClock(Start));

        await sut.Plugin.ActivateAsync(new RefreshHost().Object);
        await sut.Refresh;

        Assert.Empty(handler.Keys);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.OK)]
    public async Task FailedOrEmptyRefresh_KeepsTheListAndTheHourlyCheckRetries(HttpStatusCode status)
    {
        var savedAt = Start - TimeSpan.FromDays(2);
        var clock = new SteppingClock(Start);
        var handler = new CatalogHandler { Status = status, ModelsFor = _ => [] };
        var host = HostWithList(savedAt);
        using var sut = Create(handler, clock);

        await sut.Plugin.ActivateAsync(host.Object);
        await sut.Refresh;

        Assert.Equal("saved-model", Assert.Single(sut.Models));
        Assert.Equal(savedAt, sut.FetchedAt);

        handler.Status = HttpStatusCode.OK;
        handler.ModelsFor = key => [$"model-{key}"];
        clock.Advance(TimeSpan.FromHours(1));
        await sut.Refresh;

        Assert.Equal($"model-{KeyA}", Assert.Single(sut.Models));
        Assert.Equal(Start + TimeSpan.FromHours(1), sut.FetchedAt);
    }

    [Fact]
    public async Task RejectedKey_IsNotReportedInTheErrorLog()
    {
        var host = HostWithList(null);
        using var sut = Create(new CatalogHandler { Status = HttpStatusCode.Unauthorized }, new SteppingClock(Start));

        await sut.Plugin.ActivateAsync(host.Object);
        await sut.Refresh;

        Assert.DoesNotContain(PluginLogLevel.Error, host.LogLevels);
        Assert.Contains(PluginLogLevel.Warning, host.LogLevels);
    }

    [Fact]
    public async Task FailedKeySave_KeepsRefreshingWithTheOldKey()
    {
        var clock = new SteppingClock(Start);
        var handler = new CatalogHandler();
        var host = HostWithList(Start);
        using var sut = Create(handler, clock);
        await sut.Plugin.ActivateAsync(host.Object);
        host.FailSecretWrites = true;

        await Assert.ThrowsAsync<IOException>(() => sut.Settings.SetSettingValueAsync("api-key", KeyB));
        Assert.Equal("saved-model", Assert.Single(sut.Models));
        clock.Advance(TimeSpan.FromHours(24));
        await sut.Refresh;

        Assert.Equal([KeyA], handler.Keys);
        Assert.Equal($"model-{KeyA}", Assert.Single(sut.Models));
        Assert.Equal(KeyA, await sut.Settings.GetSettingValueAsync("api-key"));
    }

    [Fact]
    public async Task HourlyCheck_ReloadsAListThatAgedAndStopsOnDeactivation()
    {
        var clock = new SteppingClock(Start);
        var handler = new CatalogHandler();
        using var sut = Create(handler, clock);
        await sut.Plugin.ActivateAsync(HostWithList(Start - TimeSpan.FromHours(23.5)).Object);
        Assert.Empty(handler.Keys);

        clock.Advance(TimeSpan.FromHours(1));
        await sut.Refresh;
        Assert.Single(handler.Keys);

        await sut.Plugin.DeactivateAsync();
        Assert.Equal(0, clock.ActiveTimerCount);
    }

    [Fact]
    public async Task KeyChange_DropsTheOldKeysLateListAndLoadsTheNewKeysList()
    {
        var handler = new CatalogHandler { BlockedKey = KeyA };
        var host = HostWithList(null);
        using var sut = Create(handler, new SteppingClock(Start));
        await sut.Plugin.ActivateAsync(host.Object);
        var oldRefresh = sut.Refresh;
        await handler.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await sut.Settings.SetSettingValueAsync("api-key", KeyB);
        await sut.Refresh;
        handler.Release.SetResult();
        await oldRefresh;

        Assert.Equal([KeyA, KeyB], handler.Keys);
        Assert.Equal($"model-{KeyB}", Assert.Single(sut.Models));
    }

    [Fact]
    public async Task RefreshDuringAKeySave_IsNotLoadedUnderTheNewKeyAfterARestart()
    {
        var clock = new SteppingClock(Start);
        // The new key's own refresh fails, so only a list saved by the old key could survive.
        var handler = new CatalogHandler { ModelsFor = key => key == KeyA ? [$"model-{KeyA}"] : [] };
        var host = HostWithList(Start);
        using var sut = Create(handler, clock);
        await sut.Plugin.ActivateAsync(host.Object);
        var secretWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.SecretWrite = secretWrite.Task;

        var keyChange = sut.Settings.SetSettingValueAsync("api-key", KeyB);
        clock.Advance(TimeSpan.FromHours(24));
        await sut.Refresh;
        Assert.Equal([KeyA], handler.Keys);
        secretWrite.SetResult();
        await keyChange;
        await sut.Refresh;

        using var restarted = Create(handler, clock);
        await restarted.Plugin.ActivateAsync(host.Object);
        await restarted.Refresh;

        Assert.DoesNotContain($"model-{KeyA}", restarted.Models);
        Assert.Equal([KeyA, KeyB, KeyB], handler.Keys);
    }

    [Fact]
    public async Task Deactivation_DropsALateList()
    {
        var handler = new CatalogHandler { BlockedKey = KeyA };
        var host = HostWithList(null);
        using var sut = Create(handler, new SteppingClock(Start));
        await sut.Plugin.ActivateAsync(host.Object);
        var refresh = sut.Refresh;
        await handler.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var writes = host.SettingWrites;

        await sut.Plugin.DeactivateAsync();
        handler.Release.SetResult();
        await refresh;

        Assert.Equal("saved-model", Assert.Single(sut.Models));
        Assert.Equal(writes, host.SettingWrites);
    }

    [Fact]
    public async Task Validation_ReplacesARunningRefreshAndRecordsTheDate()
    {
        var handler = new CatalogHandler { BlockedKey = KeyA };
        using var sut = Create(handler, new SteppingClock(Start));
        await sut.Plugin.ActivateAsync(HostWithList(null).Object);
        var refresh = sut.Refresh;
        await handler.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        handler.BlockedKey = null;
        handler.ModelsFor = _ => ["validated-model"];

        Assert.True((await sut.Settings.ValidateAsync())!.IsSuccess);
        handler.ModelsFor = _ => ["late-model"];
        handler.Release.SetResult();
        await refresh;

        Assert.Equal("validated-model", Assert.Single(sut.Models));
        Assert.Equal(Start, sut.FetchedAt);
    }

    private RefreshHost HostWithList(DateTimeOffset? fetchedAt)
    {
        var host = new RefreshHost { Secrets = { ["api-key"] = KeyA } };
        SaveList(host, KeyA, "saved-model", fetchedAt);
        return host;
    }

    protected sealed record Subject(
        ILlmProviderPlugin Plugin,
        IPluginSettingsProvider Settings,
        Func<Task> CurrentRefresh,
        Func<DateTimeOffset?> CurrentFetchedAt) : IDisposable
    {
        public Task Refresh => CurrentRefresh();
        public DateTimeOffset? FetchedAt => CurrentFetchedAt();
        public IEnumerable<string> Models => Plugin.SupportedModels.Select(m => m.Id);
        public void Dispose() => Plugin.Dispose();
    }

    /// <summary>Answers both providers' model lists. A blocked request ignores cancellation, like a late answer.</summary>
    protected sealed class CatalogHandler : HttpMessageHandler
    {
        public List<string> Keys { get; } = [];
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public Func<string, string[]> ModelsFor { get; set; } = key => [$"model-{key}"];
        public string? BlockedKey { get; set; }
        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var key = request.Headers.Authorization?.Parameter ?? request.Headers.GetValues("x-api-key").Single();
            lock (Keys)
                Keys.Add(key);
            if (key == BlockedKey)
            {
                Blocked.TrySetResult();
                await Release.Task;
            }

            var body = JsonSerializer.Serialize(new { data = ModelsFor(key).Select(id => new { id }), has_more = false });
            return new HttpResponseMessage(Status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    protected sealed class RefreshHost
    {
        private readonly Dictionary<string, JsonElement> _settings = [];

        public RefreshHost()
        {
            var mock = new Mock<IPluginHostServices> { DefaultValue = DefaultValue.Mock };
            mock.Setup(h => h.LoadSecretAsync(It.IsAny<string>()))
                .ReturnsAsync((string key) => Secrets.GetValueOrDefault(key));
            mock.Setup(h => h.StoreSecretAsync(It.IsAny<string>(), It.IsAny<string>()))
                .Returns(async (string key, string value) =>
                {
                    if (FailSecretWrites)
                        throw new IOException("Secret store unavailable.");
                    await SecretWrite;
                    Secrets[key] = value;
                });
            mock.Setup(h => h.Log(It.IsAny<PluginLogLevel>(), It.IsAny<string>()))
                .Callback((PluginLogLevel level, string _) => LogLevels.Add(level));
            mock.Setup(h => h.NotifyCapabilitiesChanged()).Callback(() => CapabilityChanges++);
            mock.Setup(h => h.GetSetting<It.IsAnyType>(It.IsAny<string>()))
                .Returns(new InvocationFunc(call => Get(call.Method.GetGenericArguments()[0], (string)call.Arguments[0])!));
            mock.Setup(h => h.SetSetting(It.IsAny<string>(), It.IsAny<It.IsAnyType>()))
                .Callback(new InvocationAction(call => SetSetting((string)call.Arguments[0], call.Arguments[1])));
            Object = mock.Object;
        }

        public IPluginHostServices Object { get; }
        public Dictionary<string, string> Secrets { get; } = [];
        public List<PluginLogLevel> LogLevels { get; } = [];
        public bool FailSecretWrites { get; set; }
        public Task SecretWrite { get; set; } = Task.CompletedTask;
        public int CapabilityChanges { get; private set; }
        public int SettingWrites { get; private set; }

        public void SetSetting(string key, object? value)
        {
            SettingWrites++;
            _settings[key] = JsonSerializer.SerializeToElement(value);
        }

        private object? Get(Type type, string key) =>
            _settings.TryGetValue(key, out var value)
                ? value.Deserialize(type)
                : type.IsValueType ? Activator.CreateInstance(type) : null;
    }
}
