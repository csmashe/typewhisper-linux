using System.Collections.Concurrent;
using System.Text.Json;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginSystem.Tests;

/// <summary>An in-memory plugin host that background refreshes can use from another thread.</summary>
internal sealed class RefreshTestHost : IPluginHostServices
{
    private static readonly JsonSerializerOptions s_jsonOptions = new() { PropertyNameCaseInsensitive = true };
    private readonly Lock _gate = new();
    private readonly Dictionary<string, JsonElement> _settings = [];
    private int _capabilityChanges;

    public Dictionary<string, string?> Secrets { get; } = [];
    public string? FailingSettingKey { get; set; }

    /// <summary>Runs before a key is stored, so a test can hold a key change open.</summary>
    public Func<Task>? BeforeSecretStored { get; set; }

    public async Task StoreSecretAsync(string key, string value)
    {
        if (BeforeSecretStored is { } wait)
            await wait();
        lock (_gate)
            Secrets[key] = value;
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
    public IPluginPcmPlaybackService PcmPlayback { get; init; } = UnavailablePluginPcmPlaybackService.Instance;
    public IReadOnlyList<string> AvailableProfileNames => [];
    public ConcurrentQueue<string> Logs { get; } = [];
    public void Log(PluginLogLevel level, string message) => Logs.Enqueue(message);
    public int CapabilityChanges => Volatile.Read(ref _capabilityChanges);
    public void NotifyCapabilitiesChanged() => Interlocked.Increment(ref _capabilityChanges);
    public IPluginLocalization Localization { get; } = new KeyLocalization();

    public IPluginStateStore<T> OpenStateStore<T>(
        string fileName, Func<T> createDefault, PluginStateStoreOptions? options = null) where T : notnull =>
        new MemoryStateStore<T>(createDefault());

    private sealed class MemoryStateStore<T>(T value) : IPluginStateStore<T> where T : notnull
    {
        private T _value = value;

        public ValueTask<T> ReadAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(_value);

        public ValueTask<T> UpdateAsync(Func<T, T> update, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(_value = update(_value));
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
