using Moq;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class ModelSettingsMigrationTests : IDisposable
{
    private readonly string _tempDir = Path.Join(Path.GetTempPath(), $"tw-model-moves-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true);
    }

    private const string ScribeV1 = "plugin:com.typewhisper.elevenlabs:scribe_v1";
    private const string ScribeV3 = "plugin:com.typewhisper.elevenlabs:scribe_v3";

    [Fact]
    public void MigrateSettings_PersistsScribeV3ForRetiredScribeV1Selections()
    {
        Directory.CreateDirectory(_tempDir);
        var path = Path.Join(_tempDir, "settings.json");
        var settings = new SettingsService(path);
        settings.Update(current => current with
        {
            SelectedModelId = ScribeV1,
            FileTranscriptionModelOverride = ScribeV1,
            WatchFolderModelOverride = "plugin:com.typewhisper.elevenlabs:scribe_v2",
        });
        using var models = new ModelManagerService(TestPluginManagerFactory.Create(), settings);

        models.MigrateSettings();
        models.MigrateSettings();

        var saved = new SettingsService(path).Current;
        Assert.Equal(ScribeV3, saved.SelectedModelId);
        Assert.Equal(ScribeV3, saved.FileTranscriptionModelOverride);
        Assert.Equal("plugin:com.typewhisper.elevenlabs:scribe_v2", saved.WatchFolderModelOverride);
    }

    [Theory]
    [InlineData("elevenlabs", "scribe_v3")]
    [InlineData("com.typewhisper.elevenlabs", "scribe_v3")]
    [InlineData("openai-compatible", "scribe_v1")]
    [InlineData(null, "scribe_v1")]
    public void MigrateSettings_MovesBareScribeV1OnlyForElevenLabs(string? engine, string expected)
    {
        var settings = TestPluginManagerFactory.CreateSettings(new AppSettings
        {
            SelectedModelId = "plugin:com.typewhisper.elevenlabs:scribe_v2_medical",
            WatchFolderEngineOverride = engine,
            WatchFolderModelOverride = "scribe_v1",
        });
        using var models = new ModelManagerService(TestPluginManagerFactory.Create(), settings.Object);

        models.MigrateSettings();

        Assert.Equal(expected, settings.Object.Current.WatchFolderModelOverride);
        Assert.Equal("plugin:com.typewhisper.elevenlabs:scribe_v2_medical", settings.Object.Current.SelectedModelId);
    }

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
            new() { Id = "elevenlabs", Name = "ElevenLabs", TranscriptionModelOverride = ScribeV1 },
            new() { Id = "kept", Name = "Kept", TranscriptionModelOverride = "plugin:com.typewhisper.voxtral:voxtral-small-transcribe-3-0" },
            new() { Id = "global", Name = "Global" },
        };
        var service = new Mock<IProfileService>();
        service.SetupGet(s => s.Profiles).Returns(profiles);
        var updated = new List<Profile>();
        service.Setup(s => s.UpdateProfile(It.IsAny<Profile>())).Callback<Profile>(updated.Add);

        ModelManagerService.MigrateProfiles(service.Object);

        Assert.Equal(["voxtral", "assemblyai", "elevenlabs"], updated.Select(static profile => profile.Id));
        Assert.Equal("plugin:com.typewhisper.voxtral:voxtral-mini-transcribe-3-0", updated[0].TranscriptionModelOverride);
        Assert.Equal("plugin:com.typewhisper.assemblyai:assemblyai-stt-3-7", updated[1].TranscriptionModelOverride);
        Assert.Equal(ScribeV3, updated[2].TranscriptionModelOverride);
    }

    private const string Cohere032026 = "plugin:com.typewhisper.cohere:cohere-transcribe-03-2026";
    private const string Cohere2 = "plugin:com.typewhisper.cohere:cohere-transcribe-2.0";

    [Fact]
    public void ApplyOneTimeModelMoves_MovesCohere032026ToTranscribe2Once()
    {
        var settings = TestPluginManagerFactory.CreateSettings(new AppSettings
        {
            SelectedModelId = Cohere032026,
            FileTranscriptionEngineOverride = "cohere",
            FileTranscriptionModelOverride = "cohere-transcribe-03-2026",
            WatchFolderEngineOverride = "com.typewhisper.groq",
            WatchFolderModelOverride = "cohere-transcribe-03-2026",
            CompletedModelMigrations = ["earlier-move"],
        });
        var (profiles, updated) = CreateProfiles(
            new Profile { Id = "cohere", Name = "Cohere", TranscriptionModelOverride = Cohere032026 },
            new Profile { Id = "nano", Name = "Nano", TranscriptionModelOverride = "plugin:com.typewhisper.cohere:cohere-transcribe-2.0-nano" },
            new Profile { Id = "global", Name = "Global" });
        using var models = new ModelManagerService(TestPluginManagerFactory.Create(), settings.Object);

        models.ApplyOneTimeModelMoves(profiles.Object);

        var current = settings.Object.Current;
        Assert.Equal(Cohere2, current.SelectedModelId);
        Assert.Equal("cohere-transcribe-2.0", current.FileTranscriptionModelOverride);
        // A bare ID belongs to the override's engine, so another engine's model is left alone.
        Assert.Equal("cohere-transcribe-03-2026", current.WatchFolderModelOverride);
        Assert.Equal(["earlier-move", "cohere-transcribe-2"], current.CompletedModelMigrations);
        var profile = Assert.Single(updated);
        Assert.Equal("cohere", profile.Id);
        Assert.Equal(Cohere2, profile.TranscriptionModelOverride);
    }

    [Fact]
    public void ApplyOneTimeModelMoves_KeepsACohere032026ChoiceMadeAfterTheMove()
    {
        var settings = TestPluginManagerFactory.CreateSettings(new AppSettings
        {
            SelectedModelId = Cohere032026,
            CompletedModelMigrations = ["cohere-transcribe-2"],
        });
        var (profiles, updated) = CreateProfiles(
            new Profile { Id = "cohere", Name = "Cohere", TranscriptionModelOverride = Cohere032026 });
        using var models = new ModelManagerService(TestPluginManagerFactory.Create(), settings.Object);

        models.ApplyOneTimeModelMoves(profiles.Object);

        Assert.Equal(Cohere032026, settings.Object.Current.SelectedModelId);
        Assert.Empty(updated);
        settings.Verify(service => service.Update(It.IsAny<Func<AppSettings, AppSettings>>()), Times.Never);
    }

    [Fact]
    public void ApplyOneTimeModelMoves_OnAFreshInstall_OnlyRecordsTheMove()
    {
        var settings = TestPluginManagerFactory.CreateSettings(new AppSettings());
        var (profiles, updated) = CreateProfiles();
        using var models = new ModelManagerService(TestPluginManagerFactory.Create(), settings.Object);

        models.ApplyOneTimeModelMoves(profiles.Object);
        models.ApplyOneTimeModelMoves(profiles.Object);

        Assert.Null(settings.Object.Current.SelectedModelId);
        Assert.Equal(["cohere-transcribe-2"], settings.Object.Current.CompletedModelMigrations);
        Assert.Empty(updated);
        settings.Verify(service => service.Update(It.IsAny<Func<AppSettings, AppSettings>>()), Times.Once);
    }

    [Theory]
    [InlineData("""{"selectedModelId":"plugin:com.typewhisper.cohere:cohere-transcribe-03-2026","completedModelMigrations":null}""")]
    [InlineData("""{"selectedModelId":"plugin:com.typewhisper.cohere:cohere-transcribe-03-2026"}""")]
    public void ApplyOneTimeModelMoves_RunsWhenLoadedSettingsHaveNoMigrationList(string json)
    {
        Directory.CreateDirectory(_tempDir);
        var path = Path.Join(_tempDir, "settings.json");
        File.WriteAllText(path, json);
        var settings = new SettingsService(path);
        Assert.Empty(settings.Current.CompletedModelMigrations);
        var (profiles, _) = CreateProfiles();
        using var models = new ModelManagerService(TestPluginManagerFactory.Create(), settings);

        models.ApplyOneTimeModelMoves(profiles.Object);

        Assert.Equal(Cohere2, settings.Current.SelectedModelId);
        Assert.Equal(["cohere-transcribe-2"], settings.Current.CompletedModelMigrations);
    }

    private static (Mock<IProfileService> Service, List<Profile> Updated) CreateProfiles(params Profile[] profiles)
    {
        var service = new Mock<IProfileService>();
        service.SetupGet(s => s.Profiles).Returns(profiles);
        var updated = new List<Profile>();
        service.Setup(s => s.UpdateProfile(It.IsAny<Profile>())).Callback<Profile>(updated.Add);
        return (service, updated);
    }
}
