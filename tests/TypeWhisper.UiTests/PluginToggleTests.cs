using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.Linux.Views.Sections;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.UiTests;

[Collection("ui")]
public sealed class PluginToggleTests(UiSession ui)
{
    private const string PrivateText = "private-key-do-not-show";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedToggleRestoresTheRealSwitchOnTheCollapsedCardAndAllowsRetry(bool enabled)
    {
        await ui.Session.Dispatch(() =>
        {
            var plugin = new SwitchPlugin("test.plugin") { Failure = new InvalidOperationException(PrivateText) };
            WithPage(enabled, [plugin], (window, vm, manager, log) =>
            {
                var error = Loc.Instance[enabled ? "Plugins.DisableFailed" : "Plugins.EnableFailed"];
                Click(window, plugin);
                Pump(() => !vm.ToggleEnabledCommand.IsRunning);

                Assert.Equal(enabled, manager.IsEnabled(plugin.PluginId));
                Assert.Equal(enabled, Switch(window, plugin).IsChecked);
                Assert.True(Switch(window, plugin).IsEffectivelyEnabled);
                Assert.True(Shows(window, error));
                Assert.False(Shows(window, PrivateText));
                Assert.DoesNotContain(PrivateText, Assert.Single(log.Entries).Message);

                PluginManagerTestAccess.RaisePluginStateChanged(manager);
                MainWindowRenderTests.Settle();
                Assert.True(Shows(window, error));

                plugin.Failure = null;
                Click(window, plugin);
                Pump(() => !vm.ToggleEnabledCommand.IsRunning);
                vm.SelectedTab = enabled ? 1 : 0;
                MainWindowRenderTests.Settle();
                Assert.Equal(!enabled, Switch(window, plugin).IsChecked);
                Assert.False(Shows(window, error));
            });
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SwitchingOnElsewhereWhileThePageSwitchesOffEndsOnWithoutAnError()
    {
        await ui.Session.Dispatch(() =>
        {
            var plugin = new SwitchPlugin("test.plugin")
            {
                Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            };
            WithPage(true, [plugin], (window, vm, manager, _) =>
            {
                Click(window, plugin);
                Pump(() => plugin.Attempts == 1);
                var on = manager.EnablePluginAsync(plugin.PluginId);
                plugin.Gate.SetResult();
                Pump(() => on.IsCompleted && !vm.ToggleEnabledCommand.IsRunning);

                Assert.Equal(2, plugin.Attempts);
                Assert.True(manager.IsEnabled(plugin.PluginId));
                vm.SelectedTab = 0;
                MainWindowRenderTests.Settle();
                Assert.True(Switch(window, plugin).IsChecked);
                Assert.True(Switch(window, plugin).IsEffectivelyEnabled);
                Assert.False(Shows(window, Loc.Instance["Plugins.DisableFailed"]));
            });
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitingForSetupDoesNotDisableOtherPluginsOrLoseFeedbackOnRefresh(bool truncated)
    {
        await ui.Session.Dispatch(() =>
        {
            var slow = new SwitchPlugin("com.typewhisper.parakeet-ctc")
            {
                Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
                Failure = new IOException(PrivateText, truncated
                    ? new EndOfStreamException(PrivateText) : new HttpRequestException(PrivateText)),
            };
            var other = new SwitchPlugin("other");
            WithPage(false, [slow, other], (window, vm, manager, _) =>
            {
                var previous = Loc.Instance.CurrentLanguage;
                try
                {
                    Click(window, slow);
                    Pump(() => slow.Attempts == 1);
                    Assert.False(Switch(window, slow).IsEffectivelyEnabled);
                    Assert.False(Switch(window, slow).IsChecked);
                    Assert.True(Switch(window, other).IsEffectivelyEnabled);
                    Assert.True(Shows(window, Loc.Instance["Plugins.EnablingCtc"]));
                    Assert.Contains(window.GetVisualDescendants().OfType<ProgressBar>(), bar =>
                        bar is { IsEffectivelyVisible: true, IsIndeterminate: true });
                    window.SaveSnapshot(Path.Join(UiEnvironment.SnapshotDir,
                        "plugin-toggle-waiting.png"), PngBitmapEncoderOptions.Default);
                    Click(window, other);
                    Pump(() => manager.IsEnabled(other.PluginId) && vm.EnabledCount == 1);
                    Loc.Instance.CurrentLanguage = "de";
                    MainWindowRenderTests.Settle();
                    Assert.False(Switch(window, slow).IsEffectivelyEnabled);
                    Assert.False(Switch(window, slow).IsChecked);
                    Assert.True(Shows(window, Loc.Instance["Plugins.EnablingCtc"]));
                    Assert.Equal(1, slow.Attempts);
                    slow.Gate.SetResult();
                    Pump(() => Switch(window, slow).IsEffectivelyEnabled);
                    Assert.False(Switch(window, slow).IsChecked);
                    Assert.True(Shows(window, Loc.Instance["Plugins.EnableNetworkFailed"]));
                    Assert.False(Shows(window, PrivateText));
                    Assert.Equal(1, vm.DisabledCount);
                    window.SaveSnapshot(Path.Join(UiEnvironment.SnapshotDir,
                        "plugin-toggle-failed-de.png"), PngBitmapEncoderOptions.Default);
                }
                finally
                {
                    slow.Gate.TrySetResult();
                    Loc.Instance.CurrentLanguage = previous;
                }
            });
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedPersistenceRemainsVisibleOnTheOriginalTabUntilRetry(bool enabled)
    {
        await ui.Session.Dispatch(() =>
        {
            var plugin = new SwitchPlugin("test.unsaved");
            WithPage(enabled, [plugin], (window, vm, manager, _) =>
            {
                // The private test store can read its initial snapshot but cannot
                // replace a directory with settings.json.
                var path = Path.Join(manager.GetPlugin(plugin.PluginId)!.PluginDirectory, "settings.json");
                Directory.CreateDirectory(path);
                Click(window, plugin);
                Pump(() => !vm.ToggleEnabledCommand.IsRunning);
                Assert.Equal(!enabled, manager.IsEnabled(plugin.PluginId));
                Assert.Equal(enabled ? 0 : 1, vm.SelectedTab);

                PluginManagerTestAccess.RaisePluginStateChanged(manager);
                MainWindowRenderTests.Settle();
                var warning = Loc.Instance["Plugins.ToggleNotSaved"];
                var alert = Assert.Single(window.GetVisualDescendants().OfType<TextBlock>(), block =>
                    block.IsEffectivelyVisible && block.Text?.Contains(warning, StringComparison.Ordinal) == true);
                Assert.Contains(plugin.PluginName, alert.Text);
                var bounds = alert.GetTransformedBounds()!.Value;
                var visible = bounds.Bounds.TransformToAABB(bounds.Transform).Intersect(bounds.Clip);
                Assert.True(visible.Height > 0 && visible.Height >= alert.Bounds.Height - 0.5);
                window.SaveSnapshot(Path.Join(UiEnvironment.SnapshotDir,
                    $"plugin-toggle-unsaved-{enabled}.png"), PngBitmapEncoderOptions.Default);

                Directory.Delete(path);
                vm.SelectedTab = enabled ? 1 : 0;
                MainWindowRenderTests.Settle();
                Assert.Equal(!enabled, Switch(window, plugin).IsChecked);
                Click(window, plugin);
                Pump(() => !vm.ToggleEnabledCommand.IsRunning);
                Assert.True(File.Exists(path));
                Assert.Equal(enabled, manager.IsEnabled(plugin.PluginId));
                Assert.False(Shows(window, warning));
            });
        }, CancellationToken.None);
    }

    private void WithPage(bool enabled, SwitchPlugin[] plugins,
        Action<Window, PluginsSectionViewModel, PluginManager, ErrorLogService> check)
    {
        var root = Directory.CreateDirectory(Path.Join(UiEnvironment.Root, Guid.NewGuid().ToString("N"))).FullName;
        var log = new ErrorLogService(root);
        using var bus = new PluginEventBus();
        using var manager = new PluginManager(new PluginLoader(root), bus,
            ui.Services.GetRequiredService<IActiveWindowService>(), ui.Services.GetRequiredService<IProfileService>(),
            new SettingsService(Path.Join(root, "settings.json")), searchDirectories: [], errorLog: log);
        var loaded = plugins.Select(plugin =>
        {
            var manifest = new PluginManifest
            {
                Id = plugin.PluginId, Name = plugin.PluginName, Version = plugin.PluginVersion,
                AssemblyName = "test.dll", PluginClass = typeof(SwitchPlugin).FullName!,
                NetworkAccess = PluginNetworkAccess.Local, Categories = [PluginCategory.Utility],
            };
            return new LoadedPlugin(manifest, plugin, new PluginAssemblyLoadContext(root), root, PluginLoader.ResolveMetadata(manifest));
        }).ToList();
        PluginManagerTestAccess.SetLoadedPlugins(manager, loaded, enabled ? plugins.Select(p => p.PluginId) : []);
        var vm = new PluginsSectionViewModel(manager, log) { SelectedTab = enabled ? 0 : 1 };
        var window = new Window { Width = 800, Height = 700, Content = new PluginsSection { DataContext = vm } };
        window.Show();
        try
        {
            MainWindowRenderTests.Settle();
            check(window, vm, manager, log);
        }
        finally
        {
            window.Close();
        }
    }

    private static bool Shows(Window window, string text) =>
        window.GetVisualDescendants().OfType<TextBlock>().Any(block =>
            block.IsEffectivelyVisible && block.Text?.Contains(text, StringComparison.Ordinal) == true);

    private static ToggleSwitch Switch(Window window, SwitchPlugin plugin) =>
        window.GetVisualDescendants().OfType<ToggleSwitch>().Single(toggle =>
            toggle is { IsEffectivelyVisible: true, DataContext: PluginRow row } && row.Id == plugin.PluginId);

    private static void Click(Window window, SwitchPlugin plugin)
    {
        var toggle = Switch(window, plugin);
        var point = toggle.TranslatePoint(new Point(18, toggle.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        MainWindowRenderTests.Settle();
    }

    private static void Pump(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        MainWindowRenderTests.Settle();
        Assert.True(condition());
    }

    private sealed class SwitchPlugin(string id) : ITypeWhisperPlugin
    {
        public string PluginId => id;
        public string PluginName => id;
        public string PluginVersion => "1.0.0";
        public Exception? Failure { get; set; }
        public TaskCompletionSource? Gate { get; init; }
        private int _attempts;
        public int Attempts => Volatile.Read(ref _attempts);
        public Task ActivateAsync(IPluginHostServices host) => RunAsync();
        public Task DeactivateAsync() => RunAsync();

        private async Task RunAsync()
        {
            Interlocked.Increment(ref _attempts);
            if (Gate is not null)
                await Gate.Task;
            if (Failure is { } error)
                throw error;
        }

        public void Dispose() { }
    }
}
