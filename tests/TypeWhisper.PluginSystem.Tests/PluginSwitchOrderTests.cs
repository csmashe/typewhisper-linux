using System.Diagnostics;
using Moq;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Tests;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class PluginSwitchOrderTests : IDisposable
{
    private const string Id = "com.test.switched";
    private static readonly TimeSpan s_guard = TimeSpan.FromSeconds(10);
    private readonly string _root = TestPaths.CreateTempDirectory("TypeWhisper.PluginSwitchOrder");
    private readonly List<PluginManager> _managers = [];
    private readonly List<SwitchedPlugin> _plugins = [];

    private string SettingsFile => Path.Join(_root, "settings.json");

    [Theory]
    [InlineData("off on", false)]
    [InlineData("on off", false)]
    [InlineData("off on off", false)]
    [InlineData("off on", true)]
    [InlineData("on off", true)]
    [InlineData("off on off", true)]
    public async Task SwitchesRunInOrderAndTheLastOneDecides(string requests, bool slow)
    {
        var wanted = requests.Split(' ').Select(request => request == "on").ToArray();
        var plugin = Plugin();
        var manager = await StartAsync(!wanted[0], plugin);
        var gate = plugin.Hold();

        var first = Switch(manager, wanted[0]);
        await plugin.Entered.WaitAsync(s_guard);
        var later = wanted.Skip(1).Select(on => Switch(manager, on)).ToArray();
        if (slow)
        {
            await Task.Delay(100);
            Assert.All(later, request => Assert.False(request.IsCompleted));
            Assert.Equal(1, plugin.Calls);
        }

        gate.SetResult();
        Assert.Equal(PluginToggleResult.Success, await first.WaitAsync(s_guard));
        var results = await Task.WhenAll(later).WaitAsync(s_guard);

        Assert.Equal(PluginToggleResult.Success, results[^1]);
        // An "on" between two "off" is never carried out, and does not claim to be.
        Assert.All(results[..^1], result => Assert.Equal(PluginToggleResult.Superseded, result));
        Assert.Equal(wanted.Length == 2 ? 2 : 1, plugin.Calls);
        Assert.Equal(wanted[^1], manager.IsEnabled(Id));
        Assert.False(plugin.Overlapped);
        await AssertAfterRestartAsync(manager, wanted[^1]);
    }

    [Fact]
    public async Task AFailedSwitchLeavesTheNextOneItsTurn()
    {
        var plugin = Plugin();
        var manager = await StartAsync(true, plugin);
        var gate = plugin.Hold();

        var failing = Switch(manager, false);
        await plugin.Entered.WaitAsync(s_guard);
        var on = Switch(manager, true);
        var off = Switch(manager, false);
        gate.SetException(new InvalidOperationException("still busy"));

        Assert.Equal(PluginToggleResult.Failed, await failing.WaitAsync(s_guard));
        Assert.Equal(PluginToggleResult.Superseded, await on.WaitAsync(s_guard));
        Assert.Equal(PluginToggleResult.Success, await off.WaitAsync(s_guard));
        Assert.False(plugin.Overlapped);
        await AssertAfterRestartAsync(manager, false);
    }

    [Theory]
    [InlineData("off")]
    [InlineData("on")]
    [InlineData("off on")]
    [InlineData("on off")]
    [InlineData("off on off")]
    public async Task QuittingWaitsForTheRunningSwitchAndSavesTheLastRequest(string requests)
    {
        var wanted = requests.Split(' ').Select(request => request == "on").ToArray();
        var idle = Plugin("com.test.idle");
        var plugin = Plugin();
        var manager = await StartAsync(!wanted[0], idle, plugin);
        var gate = plugin.Hold();
        var first = Switch(manager, wanted[0]);
        await plugin.Entered.WaitAsync(s_guard);
        var later = wanted.Skip(1).Select(on => Switch(manager, on)).ToArray();

        var quit = Task.Run(manager.Dispose);
        // Idle plugins go first, so quitting has now seen the running switch.
        await idle.Disposed.WaitAsync(s_guard);
        gate.TrySetResult();
        await quit.WaitAsync(s_guard);

        Assert.Equal(wanted[^1], SavedState());
        Assert.False(plugin.Overlapped);
        Assert.Equal(1, plugin.Disposals);
        Assert.False(plugin.DisposedWhileRunning);
        // Every activation is ended once; the plugin was on before the first "off".
        Assert.Equal(plugin.Activations + (wanted[0] ? 0 : 1), plugin.Deactivations);
        await Task.WhenAll([first, .. later]).WaitAsync(s_guard);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QuittingDuringASwitchThatNeverFinishesKeepsTheLimitAndTheChoice(bool on)
    {
        var plugin = Plugin();
        var manager = await StartAsync(!on, plugin);
        var gate = plugin.Hold();
        var request = Switch(manager, on);
        await plugin.Entered.WaitAsync(s_guard);

        var timer = Stopwatch.StartNew();
        await Task.Run(manager.Dispose).WaitAsync(s_guard);
        Assert.InRange(timer.Elapsed, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(3));

        Assert.Equal(on, SavedState());
        Assert.Equal(1, plugin.Calls);
        // Only disposing it can stop an activation; a shutdown is left to finish.
        Assert.Equal(on ? 1 : 0, plugin.Disposals);
        gate.SetResult();
        var result = await request.WaitAsync(s_guard);
        Assert.Equal(on ? PluginToggleResult.Superseded : PluginToggleResult.Success, result);
        Assert.False(manager.IsEnabled(Id));
        await plugin.Disposed.WaitAsync(s_guard);
        Assert.Equal(1, plugin.Disposals);
        Assert.Equal(on, SavedState());
    }

    [Fact]
    public async Task QuittingWhileSwitchingOffFailsStillSavesOff()
    {
        var idle = Plugin("com.test.idle");
        var plugin = Plugin();
        var manager = await StartAsync(true, idle, plugin);
        var gate = plugin.Hold();
        var off = Switch(manager, false);
        await plugin.Entered.WaitAsync(s_guard);

        var quit = Task.Run(manager.Dispose);
        // Idle plugins go first, so quitting has now seen the running switch.
        await idle.Disposed.WaitAsync(s_guard);
        gate.SetException(new InvalidOperationException("still busy"));
        await quit.WaitAsync(s_guard);

        Assert.Equal(PluginToggleResult.Failed, await off.WaitAsync(s_guard));
        Assert.False(SavedState());
        Assert.Equal(1, plugin.Calls);
        Assert.Equal(1, plugin.Disposals);
        Assert.False(plugin.DisposedWhileRunning);
    }

    [Fact]
    public async Task ASwitchOffThatFailsBeforeQuittingWaitsForItIsNotRepeated()
    {
        var plugin = Plugin();
        var manager = await StartAsync(true, plugin);
        var gate = plugin.Hold();
        var off = Switch(manager, false);
        await plugin.Entered.WaitAsync(s_guard);
        manager.StopSwitching();
        gate.SetException(new InvalidOperationException("still busy"));
        await off.WaitAsync(s_guard);

        await Task.Run(manager.Dispose).WaitAsync(s_guard);

        Assert.Equal(1, plugin.Calls);
        Assert.Equal(1, plugin.Disposals);
    }

    [Fact]
    public async Task SeveralHangingSwitchesShareOneLimitAndLeaveOthersTheirTime()
    {
        var first = Plugin("com.test.first");
        var second = Plugin("com.test.second");
        var busy = Plugin();
        var manager = await StartAsync(true, first, second, busy);
        first.Hold();
        second.Hold();
        var offs = new[] { manager.DisablePluginAsync(first.PluginId), manager.DisablePluginAsync(second.PluginId) };
        await Task.WhenAll(first.Entered, second.Entered).WaitAsync(s_guard);
        // Needs more than the minimum every plugin gets.
        busy.Delay = TimeSpan.FromMilliseconds(500);

        var timer = Stopwatch.StartNew();
        await Task.Run(manager.Dispose).WaitAsync(s_guard);

        Assert.InRange(timer.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(3));
        Assert.Equal(1, busy.Disposals);
        Assert.False(busy.DisposedWhileRunning);
        Assert.False(SavedState(first.PluginId));
        Assert.False(SavedState(second.PluginId));
        Assert.True(SavedState());
        Assert.All(offs, off => Assert.False(off.IsCompleted));
    }

    [Fact]
    public async Task OtherPluginsSwitchWhileOneHangs()
    {
        var other = Plugin("com.test.other");
        var hanging = Plugin();
        var manager = await StartAsync(true, hanging, other);
        hanging.Hold();
        var off = Switch(manager, false);
        await hanging.Entered.WaitAsync(s_guard);
        var on = Switch(manager, true);

        Assert.Equal(PluginToggleResult.Success, await manager.DisablePluginAsync(other.PluginId).WaitAsync(s_guard));
        Assert.Equal(PluginToggleResult.Success, await manager.EnablePluginAsync(other.PluginId).WaitAsync(s_guard));
        Assert.True(manager.IsEnabled(other.PluginId));
        Assert.False(off.IsCompleted || on.IsCompleted);
    }

    [Fact]
    public async Task StartupDoesNotWaitForAPluginTheUserSwitchesOff()
    {
        var starting = Plugin("com.test.starting");
        var startGate = starting.Hold();
        var hanging = Plugin();
        var manager = Create(starting, hanging);
        var startup = manager.InitializeAsync();
        await starting.Entered.WaitAsync(s_guard);
        await Switch(manager, true).WaitAsync(s_guard);
        hanging.Hold();
        _ = Switch(manager, false);
        await hanging.Entered.WaitAsync(s_guard);

        startGate.SetResult();

        await startup.WaitAsync(s_guard);
        Assert.Equal(2, hanging.Calls);
    }

    [Fact]
    public async Task QuittingOnTheThreadThatAskedForTheSwitchDoesNotWaitForItself()
    {
        var plugin = Plugin();
        var manager = await StartAsync(true, plugin);
        plugin.Delay = TimeSpan.FromMilliseconds(100);

        var timer = Stopwatch.StartNew();
        await Task.Run(() =>
        {
            // Never runs what is posted to it, like a UI thread that is blocked by quitting.
            SynchronizationContext.SetSynchronizationContext(new DeafContext());
            try
            {
                _ = Switch(manager, false);
                manager.Dispose();
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(null);
            }
        }).WaitAsync(s_guard);

        Assert.False(SavedState());
        Assert.InRange(timer.Elapsed, TimeSpan.Zero, TimeSpan.FromMilliseconds(900));
        Assert.Equal(1, plugin.Disposals);
        Assert.Equal(1, plugin.Deactivations);
    }

    [Fact]
    public async Task QuittingWithoutDisposingSavesTheLastRequestToo()
    {
        var plugin = Plugin();
        var manager = await StartAsync(true, plugin);
        var gate = plugin.Hold();
        var off = Switch(manager, false);
        await plugin.Entered.WaitAsync(s_guard);
        var on = Switch(manager, true);
        var lastOff = Switch(manager, false);

        manager.StopSwitching();

        Assert.False(SavedState());
        Assert.Equal(PluginToggleResult.Superseded, await Switch(manager, true).WaitAsync(s_guard));
        gate.SetResult();
        await Task.WhenAll(off, on, lastOff).WaitAsync(s_guard);
        Assert.False(SavedState());
    }

    private static Task<PluginToggleResult> Switch(PluginManager manager, bool on) =>
        on ? manager.EnablePluginAsync(Id) : manager.DisablePluginAsync(Id);

    private bool SavedState(string id = Id) =>
        new SettingsService(SettingsFile).Load().PluginEnabledState.GetValueOrDefault(id, true);

    private async Task AssertAfterRestartAsync(PluginManager manager, bool on)
    {
        await Task.Run(manager.Dispose).WaitAsync(s_guard);
        var next = Create(Plugin());
        await next.InitializeAsync().WaitAsync(s_guard);
        Assert.Equal(on, next.IsEnabled(Id));
    }

    private async Task<PluginManager> StartAsync(bool on, params SwitchedPlugin[] plugins)
    {
        var manager = Create(plugins);
        await manager.InitializeAsync().WaitAsync(s_guard);
        foreach (var plugin in plugins)
        {
            var result = on ? manager.EnablePluginAsync(plugin.PluginId) : manager.DisablePluginAsync(plugin.PluginId);
            Assert.Equal(PluginToggleResult.Success, await result.WaitAsync(s_guard));
            plugin.ResetCounts();
        }

        return manager;
    }

    private SwitchedPlugin Plugin(string id = Id)
    {
        var plugin = new SwitchedPlugin(id);
        _plugins.Add(plugin);
        return plugin;
    }

    private PluginManager Create(params SwitchedPlugin[] plugins)
    {
        var profiles = new Mock<IProfileService>();
        profiles.Setup(p => p.Profiles).Returns(new List<Profile>());
        var assembly = typeof(PluginSwitchOrderTests).Assembly.Location;
        var manager = new PluginManager(
            new PluginLoader(Path.Join(_root, "data")),
            new PluginEventBus(),
            Mock.Of<IActiveWindowService>(),
            profiles.Object,
            new SettingsService(SettingsFile),
            [],
            pluginShutdownTimeout: TimeSpan.FromSeconds(1)
        )
        {
            DiscoverPlugins = () => plugins.Select(plugin =>
            {
                var manifest = new PluginManifest
                {
                    Id = plugin.PluginId,
                    Name = plugin.PluginId,
                    Version = "1.0.0",
                    AssemblyName = "fake.dll",
                    PluginClass = "Fake",
                    NetworkAccess = PluginNetworkAccess.Local,
                    Categories = [PluginCategory.Utility],
                };
                return new LoadedPlugin(
                    manifest,
                    plugin,
                    new PluginAssemblyLoadContext(assembly),
                    Path.GetDirectoryName(assembly)!,
                    PluginLoader.ResolveMetadata(manifest)
                );
            }).ToList(),
        };
        _managers.Add(manager);
        return manager;
    }

    public void Dispose()
    {
        foreach (var plugin in _plugins)
        {
            plugin.Release();
        }

        foreach (var manager in _managers)
        {
            manager.Dispose();
        }

        TestPaths.DeleteDirectory(_root);
    }

    private sealed class DeafContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) { }
    }

    // A second shutdown while one runs returns at once, as in plugins that only guard against re-entry.
    private sealed class SwitchedPlugin(string id) : ITypeWhisperPlugin
    {
        private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile TaskCompletionSource? _gate;
        private TaskCompletionSource? _held;
        private int _activations, _deactivations, _disposals, _running;

        public string PluginId => id;
        public string PluginName => id;
        public string PluginVersion => "1.0.0";
        public TimeSpan Delay { get; set; } = TimeSpan.FromMilliseconds(1);
        public int Activations => Volatile.Read(ref _activations);
        public int Deactivations => Volatile.Read(ref _deactivations);
        public int Calls => Activations + Deactivations;
        public int Disposals => Volatile.Read(ref _disposals);
        public volatile bool Overlapped;
        public volatile bool DisposedWhileRunning;
        public Task Entered => _entered.Task;
        public Task Disposed => _disposed.Task;

        // Only the next call waits for the gate.
        public TaskCompletionSource Hold()
        {
            _entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _gate = _held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void Release() => _held?.TrySetResult();

        public void ResetCounts()
        {
            _activations = 0;
            _deactivations = 0;
        }

        public Task ActivateAsync(IPluginHostServices host)
        {
            Interlocked.Increment(ref _activations);
            return RunAsync();
        }

        public Task DeactivateAsync()
        {
            Interlocked.Increment(ref _deactivations);
            return RunAsync();
        }

        private async Task RunAsync()
        {
            if (Interlocked.Increment(ref _running) > 1)
            {
                Overlapped = true;
                Interlocked.Decrement(ref _running);
                return;
            }

            try
            {
                _entered.TrySetResult();
                if (_gate is { } gate)
                {
                    _gate = null;
                    await gate.Task;
                }

                await Task.Delay(Delay);
            }
            finally
            {
                Interlocked.Decrement(ref _running);
            }
        }

        public void Dispose()
        {
            DisposedWhileRunning |= Volatile.Read(ref _running) > 0;
            Interlocked.Increment(ref _disposals);
            _disposed.TrySetResult();
        }
    }
}
