using Moq;
using System.Text.Json;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.Plugin.Webhook;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class PluginStartupFailureTests : IDisposable
{
    private static readonly string[] s_categories = ["integration"];
    private readonly string _root = TestPaths.CreateTempDirectory("plugin-startup");
    private string Installed => Path.Join(_root, "installed");
    private string LogDirectory => Path.Join(_root, "log");

    public void Dispose() => TestPaths.DeleteDirectory(_root);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task InvalidIdSkipsOnlyTheOffendingFolder(string? id)
    {
        StagePlugin(Installed, "bad-id", id);
        StagePlugin(Installed, "healthy", "com.typewhisper.webhook");
        using var manager = CreateManager(new PluginLoader(Path.Join(_root, "data")));

        await manager.InitializeAsync();

        Assert.Equal("com.typewhisper.webhook", Assert.Single(manager.AllPlugins).Manifest.Id);
        var failure = Assert.Single(new PluginsSectionViewModel(manager).LoadFailures);
        Assert.Equal("bad-id", failure.FolderName);
        Assert.Contains("id", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("bad-id", Assert.Single(new ErrorLogService(LogDirectory).Entries).Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedCopyIsReportedOnceAlongsideHealthyPlugins(bool brokenPriorInstall)
    {
        var source = Path.Join(_root, "bundle");
        StagePlugin(source, "healthy", "com.typewhisper.webhook");
        StagePlugin(source, "missing", "test.missing");
        if (brokenPriorInstall)
        {
            var broken = Directory.CreateDirectory(Path.Join(Installed, "missing"));
            await File.WriteAllTextAsync(Path.Join(broken.FullName, PluginManifest.FileName), "{}");
        }

        var loader = new PluginLoader(Path.Join(_root, "data"));
        using var manager = CreateManager(loader);
        var vm = new PluginsSectionViewModel(manager, null, TimeSpan.FromSeconds(10), postToUi: action => action());
        var count = BundledPluginDeployer.DeployIfMissing(source, Installed, (file, target) =>
        {
            if (Path.GetFileName(Path.GetDirectoryName(file)) == "missing")
                throw new IOException("secret file detail", 28);
            File.Copy(file, target);
        }, reportFailure: loader.RecordDeploymentFailure);

        await manager.InitializeAsync();

        Assert.Equal(1, count);
        Assert.Equal("com.typewhisper.webhook", Assert.Single(manager.AllPlugins).Manifest.Id);
        Assert.True(vm.HasLoadFailures);
        var failure = Assert.Single(vm.LoadFailures);
        Assert.Equal("missing", failure.FolderName);
        Assert.Contains("disk space", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret", failure.Message);
        var entry = Assert.Single(new ErrorLogService(LogDirectory).Entries);
        Assert.Equal(ErrorCategory.Plugin, entry.Category);
        Assert.Contains("missing", entry.Message);
        Assert.Contains(failure.Message, entry.Message);
        Assert.DoesNotContain("secret", entry.Message);
    }

    [Fact]
    public async Task FailedUpdateKeepsWorkingCopyAndDoesNotLeaveAStaleWarningOnNextPass()
    {
        var source = Path.Join(_root, "bundle");
        StagePlugin(source, "webhook", "com.typewhisper.webhook");
        StagePlugin(Installed, "webhook", "com.typewhisper.webhook");
        var loader = new PluginLoader(Path.Join(_root, "data"));
        using (var manager = CreateManager(loader))
        {
            BundledPluginDeployer.DeployIfMissing(source, Installed,
                copyFile: (_, _) => throw new UnauthorizedAccessException("private path"),
                reportFailure: loader.RecordDeploymentFailure);
            await manager.InitializeAsync();

            Assert.Single(manager.AllPlugins);
            var warning = Assert.Single(manager.LoadFailures);
            Assert.Contains("Permission denied", warning.Message);
            Assert.DoesNotContain("private path", warning.Message);
        }

        using var restarted = CreateManager(loader);
        await restarted.InitializeAsync();
        Assert.Single(restarted.AllPlugins);
        Assert.Empty(restarted.LoadFailures);
    }

    private PluginManager CreateManager(PluginLoader loader)
    {
        Directory.CreateDirectory(LogDirectory);
        return new PluginManager(
            loader, new PluginEventBus(), Mock.Of<IActiveWindowService>(), Mock.Of<IProfileService>(),
            TestPluginManagerFactory.CreateSettings(new AppSettings()).Object,
            [Installed], new ErrorLogService(LogDirectory));
    }

    // Stage a real, disabled plugin so discovery exercises the loader without activating any provider.
    private static void StagePlugin(string root, string folder, string? id)
    {
        var directory = Directory.CreateDirectory(Path.Join(root, folder)).FullName;
        var assembly = typeof(WebhookPlugin).Assembly.Location;
        var assemblyName = Path.GetFileName(assembly);
        File.Copy(assembly, Path.Join(directory, assemblyName));
        File.WriteAllText(Path.Join(directory, PluginManifest.FileName), JsonSerializer.Serialize(new
        {
            id, name = "Test webhook", version = "1.0.0", assemblyName,
            pluginClass = typeof(WebhookPlugin).FullName,
            networkAccess = "network",
            categories = s_categories,
        }));
    }
}
