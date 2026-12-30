using Moq;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class PluginToggleStateTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private const string Id = "test.switch";

    public void Dispose() => _root.Delete(recursive: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BusyStateIsSharedAcrossCategoriesAndSurvivesRefresh(bool enabled)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = Plugin();
        if (enabled)
            fake.Setup(p => p.DeactivateAsync()).Callback(() => started.TrySetResult()).Returns(gate.Task);
        else
            fake.Setup(p => p.ActivateAsync(It.IsAny<IPluginHostServices>())).Callback(() => started.TrySetResult()).Returns(gate.Task);
        var loaded = TestPluginManagerFactory.CreateLoadedPlugin(_root.FullName, Id, fake.Object,
            categories: [PluginCategory.Utility, PluginCategory.Integration]);
        using var manager = TestPluginManagerFactory.Create(loadedPlugins: [loaded], activatedPluginIds: enabled ? [Id] : []);
        var vm = CreatePage(manager);
        var rows = (enabled ? vm.EnabledGroups : vm.DisabledGroups).SelectMany(group => group.Plugins).ToArray();
        Assert.Equal(2, rows.Length);
        Assert.Same(rows[0], rows[1]);

        var operation = vm.ToggleEnabledCommand.ExecuteAsync(rows[0]);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            PluginManagerTestAccess.RaisePluginStateChanged(manager);
            Assert.True(rows[0].IsToggling);
            Assert.Equal(Loc.Instance[enabled ? "Plugins.Disabling" : "Plugins.Enabling"], rows[0].ToggleMessage);
            Assert.False(vm.ToggleEnabledCommand.CanExecute(rows[1]));
            await vm.ToggleEnabledCommand.ExecuteAsync(rows[1]);
        }
        finally
        {
            gate.TrySetResult();
            await operation.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(!enabled, manager.IsEnabled(Id));
        var moved = (enabled ? vm.DisabledGroups : vm.EnabledGroups).SelectMany(group => group.Plugins).First();
        Assert.Null(moved.ToggleMessage);
        Assert.False(moved.IsToggling);
        if (enabled)
            fake.Verify(p => p.DeactivateAsync(), Times.Once);
        else
            fake.Verify(p => p.ActivateAsync(It.IsAny<IPluginHostServices>()), Times.Once);
    }

    [Theory]
    [InlineData("timeout", "Plugins.EnableTimedOut")]
    [InlineData("network", "Plugins.EnableNetworkFailed")]
    [InlineData("file", "Plugins.EnableFileFailed")]
    public async Task FailureIsClassifiedAndDoesNotFollowAReplacement(string kind, string key)
    {
        var fake = Plugin();
        Exception failure = kind switch
        {
            "timeout" => new TimeoutException("private", new OperationCanceledException()),
            "network" => new IOException("private", new HttpRequestException("private")),
            _ => new UnauthorizedAccessException("private"),
        };
        fake.Setup(p => p.ActivateAsync(It.IsAny<IPluginHostServices>())).ThrowsAsync(failure);
        var loaded = TestPluginManagerFactory.CreateLoadedPlugin(_root.FullName, Id, fake.Object);
        using var manager = TestPluginManagerFactory.Create(loadedPlugins: [loaded]);
        var vm = CreatePage(manager);
        var original = Assert.Single(Assert.Single(vm.DisabledGroups).Plugins);
        await vm.ToggleEnabledCommand.ExecuteAsync(original);
        Assert.Equal(Loc.Instance[key], original.ToggleMessage);
        Assert.DoesNotContain("private", original.ToggleMessage);
        var replacement = TestPluginManagerFactory.CreateLoadedPlugin(_root.FullName, Id, Plugin().Object);
        PluginManagerTestAccess.SetLoadedPlugins(manager, [replacement], []);
        var current = Assert.Single(Assert.Single(vm.DisabledGroups).Plugins);
        Assert.Null(current.ToggleMessage);
        await vm.ToggleEnabledCommand.ExecuteAsync(original);
        Assert.False(manager.IsEnabled(Id));
        loaded.LoadContext.Unload();
    }

    [Fact]
    public async Task FailedSettingsWriteStillReportsTheActualState()
    {
        var settings = TestPluginManagerFactory.CreateSettings(new AppSettings());
        settings.Setup(s => s.Update(It.IsAny<Func<AppSettings, AppSettings>>()))
            .Throws(new UnauthorizedAccessException("private"));
        await using var bus = new PluginEventBus();
        using var manager = new PluginManager(new PluginLoader(_root.FullName), bus,
            Mock.Of<IActiveWindowService>(), Mock.Of<IProfileService>(), settings.Object, searchDirectories: []);
        var loaded = TestPluginManagerFactory.CreateLoadedPlugin(_root.FullName, Id, Plugin().Object);
        PluginManagerTestAccess.SetLoadedPlugins(manager, [loaded], []);
        var vm = CreatePage(manager);
        await vm.ToggleEnabledCommand.ExecuteAsync(Assert.Single(Assert.Single(vm.DisabledGroups).Plugins));

        var current = Assert.Single(Assert.Single(vm.EnabledGroups).Plugins);
        Assert.True(current.IsEnabled);
        Assert.Equal(Loc.Instance["Plugins.ToggleNotSaved"], current.ToggleMessage);
        PluginManagerTestAccess.RaisePluginStateChanged(manager);
        Assert.Equal(Loc.Instance["Plugins.ToggleNotSaved"], Assert.Single(Assert.Single(vm.EnabledGroups).Plugins).ToggleMessage);
    }

    private static PluginsSectionViewModel CreatePage(PluginManager manager) =>
        new(manager, null, TimeSpan.FromSeconds(5), postToUi: action => action());

    private static Mock<ITypeWhisperPlugin> Plugin()
    {
        var plugin = new Mock<ITypeWhisperPlugin>();
        plugin.SetupGet(p => p.PluginId).Returns(Id);
        plugin.SetupGet(p => p.PluginName).Returns("Test");
        plugin.SetupGet(p => p.PluginVersion).Returns("1.0");
        return plugin;
    }
}
