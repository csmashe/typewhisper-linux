using System.Diagnostics;
using TypeWhisper.Core;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Ipc;
using Xunit;

namespace TypeWhisper.Linux.Tests;

/// <summary>
///     HOME is mutated in place, safe only because the assembly disables test parallelization.
/// </summary>
public sealed class MisplacedProfileTests : IDisposable
{
    private readonly string _home = Path.Join(
        Path.GetTempPath(),
        "tw-misplaced-" + Guid.NewGuid().ToString("N")
    );

    private readonly string? _originalHome = Environment.GetEnvironmentVariable("HOME");

    private string Profile => Path.Join(_home, "TypeWhisper");
    private string DataFolder => Path.Join(_home, ".local", "share", "TypeWhisper");

    public MisplacedProfileTests()
    {
        // BasePath freezes on first access; touch it before redirecting HOME.
        _ = TypeWhisperEnvironment.BasePath;
        Directory.CreateDirectory(_home);
        Environment.SetEnvironmentVariable("HOME", _home);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("HOME", _originalHome);
        try
        {
            Directory.Delete(_home, true);
        }
        catch
        {
            /* best effort */
        }
    }

    [Fact]
    public void ProfileIsMovedWhenTheDataFolderDoesNotExist()
    {
        CreateProfile(Profile);

        var found = Find();
        Assert.Null(found.Obstacle);
        Assert.Null(found.Move());

        Assert.False(Path.Exists(Profile));
        Assert.Equal(Settings, File.ReadAllText(Path.Join(DataFolder, "settings.json")));
        Assert.Null(MisplacedProfile.Find(DataFolder));
    }

    [Fact]
    public void ExistingDataFolderIsLeftAlone()
    {
        CreateProfile(Profile);
        // As when another start creates the folder between the check and the move.
        var found = Find();
        Directory.CreateDirectory(DataFolder);
        File.WriteAllText(Path.Join(DataFolder, "current"), "");

        Assert.NotNull(found.Move());
        Assert.Contains("already exists", Find().Move());

        Assert.Equal(Settings, File.ReadAllText(Path.Join(Profile, "settings.json")));
        Assert.Equal([Path.Join(DataFolder, "current")], Directory.GetFileSystemEntries(DataFolder));
    }

    [Fact]
    public void SecondOfTwoSimultaneousStartsChangesNothing()
    {
        CreateProfile(Profile);
        var first = Find();
        var second = Find();

        Assert.Null(first.Move());
        Assert.Null(second.Move());

        Assert.Equal(Settings, File.ReadAllText(Path.Join(DataFolder, "settings.json")));
    }

    [Fact]
    public void LinkIsNotMoved()
    {
        CreateProfile(Path.Join(_home, "elsewhere"));
        Directory.CreateSymbolicLink(Profile, Path.Join(_home, "elsewhere"));

        Assert.Null(MisplacedProfile.Find(DataFolder));
        File.WriteAllText(Path.Join(_home, "elsewhere", "secret-protection.key"), "");
        AssertStays("it is a link");
    }

    [Fact]
    public void ProfileWithALinkedFolderIsNotMoved()
    {
        CreateProfile(Profile);
        var audio = Path.Join(Profile, "Audio");
        Directory.Move(audio, Path.Join(_home, "recordings"));
        Directory.CreateSymbolicLink(audio, Path.Join(_home, "recordings"));

        AssertStays("it contains a link");
    }

    [Fact]
    public void ProfileWithANestedLinkIsNotMoved()
    {
        CreateProfile(Profile);
        Directory.CreateDirectory(Path.Join(_home, "models"));
        Directory.CreateSymbolicLink(Path.Join(Profile, "Models", "linked"), "../../models");

        AssertStays("it contains a link");
    }

    [Fact]
    public void ProfileWithUnreadableSettingsIsNotMoved()
    {
        CreateProfile(Profile);
        File.WriteAllText(Path.Join(Profile, "settings.json"), "not JSON");
        File.WriteAllText(Path.Join(Profile, "secret-protection.key"), "");

        AssertStays("settings.json could not be read");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{\"name\": \"some other program\"}")]
    [InlineData("not JSON")]
    public void FolderOfAnotherProgramIsNeitherMovedNorReported(string? settings)
    {
        CreateProfile(Profile);
        File.Delete(Path.Join(Profile, "settings.json"));
        if (settings is not null)
        {
            File.WriteAllText(Path.Join(Profile, "settings.json"), settings);
        }

        Assert.Null(MisplacedProfile.Find(DataFolder));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnObstacleDoesNotIdentifyAnotherProgramsFolderAsAProfile(bool destinationExists)
    {
        CreateProfile(Profile);
        File.WriteAllText(Path.Join(Profile, "settings.json"), "{}");
        if (destinationExists)
        {
            Directory.CreateDirectory(DataFolder);
        }
        else
        {
            File.CreateSymbolicLink(Path.Join(Profile, "link"), Path.Join(_home, "elsewhere"));
        }

        Assert.Null(MisplacedProfile.Find(DataFolder));
    }

    [Fact]
    public async Task PipeInPlaceOfTheSettingsDoesNotBlock()
    {
        CreateProfile(Profile);
        File.Delete(Path.Join(Profile, "settings.json"));
        using (var mkfifo = Process.Start("mkfifo", Path.Join(Profile, "settings.json")))
        {
            await mkfifo.WaitForExitAsync();
        }

        Assert.Null(await Task.Run(() => MisplacedProfile.Find(DataFolder)).WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void RelativeHomeIsNotSearched()
    {
        CreateProfile(Profile);
        Environment.SetEnvironmentVariable("HOME", Path.GetRelativePath(Environment.CurrentDirectory, _home));

        Assert.Null(MisplacedProfile.Find(DataFolder));
    }

    [Fact]
    public void SocketFolderDoesNotCreateTheDataFolderBeforeTheMove()
    {
        var runtimeDirectory = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        try
        {
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", null);
            SocketPathResolver.UnmovedProfileFolder = Profile;

            Assert.Equal(
                Path.Join(Profile, "Runtime", "control.sock"),
                SocketPathResolver.ResolveControlSocketPath(Path.Join(DataFolder, "Runtime"))
            );
            Assert.Empty(Directory.GetFileSystemEntries(_home));
        }
        finally
        {
            SocketPathResolver.UnmovedProfileFolder = null;
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", runtimeDirectory);
        }
    }

    [Fact]
    public void LinkToTheDataFolderIsNotReported()
    {
        CreateProfile(DataFolder);
        Directory.CreateSymbolicLink(Profile, DataFolder);

        Assert.Null(MisplacedProfile.Find(DataFolder));
        // XDG_DATA_HOME set to the home folder.
        Assert.Null(MisplacedProfile.Find(Profile));
    }

    private MisplacedProfile Find()
    {
        var found = MisplacedProfile.Find(DataFolder);
        Assert.NotNull(found);
        return found;
    }

    private void AssertStays(string reason)
    {
        Assert.Contains(reason, Find().Move());
        Assert.True(Path.Exists(Profile));
        Assert.False(Path.Exists(DataFolder));
    }

    private const string Settings = "{\"toggleHotkey\": \"F9\", \"autoPaste\": true}";

    private static void CreateProfile(string path)
    {
        foreach (var name in (string[])["Audio", "Data", "Logs", "Models", "PluginData", "Plugins"])
        {
            Directory.CreateDirectory(Path.Join(path, name));
        }

        File.WriteAllText(Path.Join(path, "settings.json"), Settings);
    }
}
