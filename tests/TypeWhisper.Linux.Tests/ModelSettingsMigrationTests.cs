using Moq;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class ModelSettingsMigrationTests
{
    [Theory]
    [InlineData("plugin:com.typewhisper.assemblyai:universal-3-pro")]
    [InlineData("plugin:com.typewhisper.assemblyai:universal-3-5-pro")]
    public void MigrateSettings_MovesRetiredAssemblyAiProSelectionsToStt37(string retired)
    {
        const string current = "plugin:com.typewhisper.assemblyai:assemblyai-stt-3-7";
        var settings = TestPluginManagerFactory.CreateSettings(new AppSettings
        {
            SelectedModelId = retired,
            FileTranscriptionModelOverride = retired,
            WatchFolderModelOverride = "plugin:com.typewhisper.assemblyai:universal-2",
        });
        using var models = new ModelManagerService(TestPluginManagerFactory.Create(), settings.Object);

        models.MigrateSettings();

        Assert.Equal(current, settings.Object.Current.SelectedModelId);
        Assert.Equal(current, settings.Object.Current.FileTranscriptionModelOverride);
        Assert.Equal("plugin:com.typewhisper.assemblyai:universal-2", settings.Object.Current.WatchFolderModelOverride);
    }

    [Fact]
    public void MigrateSettings_MovesBareRetiredAssemblyAiOverridesOnlyForTheAssemblyAiEngine()
    {
        var settings = TestPluginManagerFactory.CreateSettings(new AppSettings
        {
            FileTranscriptionEngineOverride = "assemblyai",
            FileTranscriptionModelOverride = "universal-3-5-pro",
            WatchFolderEngineOverride = "com.typewhisper.openai-compatible",
            WatchFolderModelOverride = "universal-3-pro",
        });
        using var models = new ModelManagerService(TestPluginManagerFactory.Create(), settings.Object);

        models.MigrateSettings();

        Assert.Equal("assemblyai-stt-3-7", settings.Object.Current.FileTranscriptionModelOverride);
        Assert.Equal("universal-3-pro", settings.Object.Current.WatchFolderModelOverride);
    }

    [Theory]
    [InlineData("plugin:com.typewhisper.voxtral:mistral-whisper")]
    [InlineData("plugin:com.typewhisper.voxtral:voxtral-mini-latest")]
    public void MigrateSettings_MovesEarlierVoxtralSelectionsToMiniTranscribe3(string earlier)
    {
        const string current = "plugin:com.typewhisper.voxtral:voxtral-mini-transcribe-3-0";
        var settings = TestPluginManagerFactory.CreateSettings(new AppSettings
        {
            SelectedModelId = earlier,
            FileTranscriptionModelOverride = earlier,
            WatchFolderModelOverride = "plugin:com.typewhisper.voxtral:voxtral-small-transcribe-3-0",
        });
        using var models = new ModelManagerService(TestPluginManagerFactory.Create(), settings.Object);

        models.MigrateSettings();

        Assert.Equal(current, settings.Object.Current.SelectedModelId);
        Assert.Equal(current, settings.Object.Current.FileTranscriptionModelOverride);
        Assert.Equal(
            "plugin:com.typewhisper.voxtral:voxtral-small-transcribe-3-0",
            settings.Object.Current.WatchFolderModelOverride);
    }

    [Fact]
    public void MigrateProfiles_MovesRetiredTranscriptionOverrides()
    {
        var profiles = new List<Profile>
        {
            new() { Id = "voxtral", Name = "Voxtral", TranscriptionModelOverride = "plugin:com.typewhisper.voxtral:voxtral-mini-latest" },
            new() { Id = "assemblyai", Name = "AssemblyAI", TranscriptionModelOverride = "plugin:com.typewhisper.assemblyai:universal-3-5-pro" },
            new() { Id = "kept", Name = "Kept", TranscriptionModelOverride = "plugin:com.typewhisper.voxtral:voxtral-small-transcribe-3-0" },
            new() { Id = "global", Name = "Global" },
        };
        var service = new Mock<IProfileService>();
        service.SetupGet(s => s.Profiles).Returns(profiles);
        var updated = new List<Profile>();
        service.Setup(s => s.UpdateProfile(It.IsAny<Profile>())).Callback<Profile>(updated.Add);

        ModelManagerService.MigrateProfiles(service.Object);

        Assert.Equal(["voxtral", "assemblyai"], updated.Select(static profile => profile.Id));
        Assert.Equal("plugin:com.typewhisper.voxtral:voxtral-mini-transcribe-3-0", updated[0].TranscriptionModelOverride);
        Assert.Equal("plugin:com.typewhisper.assemblyai:assemblyai-stt-3-7", updated[1].TranscriptionModelOverride);
    }
}
