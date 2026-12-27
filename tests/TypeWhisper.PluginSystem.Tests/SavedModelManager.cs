using System.Reflection;
using Moq;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.PluginSDK;
using TypeWhisper.Tests;

namespace TypeWhisper.PluginSystem.Tests;

/// <summary>
///     A <see cref="ModelManagerService" /> over one real plugin with <c>modelId</c> as the app's saved
///     default model, so tests load a model the way a dictation does.
/// </summary>
internal sealed class SavedModelManager : IDisposable
{
    private readonly string _directory = TestPaths.CreateTempDirectory("TypeWhisper.SavedModel");
    private readonly PluginManager _plugins;
    private readonly ITranscriptionEngineRole _engine;

    public SavedModelManager(ITranscriptionEngineRole engine, string modelId)
    {
        _engine = engine;
        var settings = new Mock<ISettingsService>();
        settings.SetupGet(service => service.Current).Returns(new AppSettings
        {
            SelectedModelId = ModelManagerService.GetPluginModelId(engine.PluginId, modelId),
        });
        var profiles = new Mock<IProfileService>();
        profiles.SetupGet(service => service.Profiles).Returns([]);
        _plugins = new PluginManager(
            new PluginLoader(Path.Join(_directory, "PluginData")),
            new PluginEventBus(),
            Mock.Of<IActiveWindowService>(), profiles.Object, settings.Object, []);
        typeof(PluginManager)
            .GetField("_transcriptionEngines", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(_plugins, new List<ITranscriptionEngineRole> { engine });
        Models = new ModelManagerService(_plugins, settings.Object);
    }

    public ModelManagerService Models { get; }

    /// <summary>Loads the app's default model, or <paramref name="modelId" />, and returns the model the engine uses.</summary>
    public async Task<string?> AcquireAsync(string? modelId = null)
    {
        await using var lease = await Models.AcquireTranscriptionAsync(modelId);
        return lease.Plugin.SelectedModelId;
    }

    /// <summary>Loads the model the engine reports, like an API call that names only the engine.</summary>
    public Task<string?> AcquireInUseAsync() =>
        AcquireAsync(ModelManagerService.GetPluginModelId(_engine.PluginId, _engine.SelectedModelId!));

    public void Dispose()
    {
        Models.Dispose();
        _plugins.Dispose();
        TestPaths.DeleteDirectory(_directory);
    }
}
