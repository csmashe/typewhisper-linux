using System.Diagnostics;
using Xunit;

namespace TypeWhisper.Linux.Tests;

/// <summary>
///     Starts the real app, because it resolves its data folder once per process. HOME and the XDG
///     variables are set for the child only.
/// </summary>
public sealed class DataFolderTests : IDisposable
{
    private readonly string _root = Path.Join(
        Path.GetTempPath(),
        "tw-data-folder-" + Guid.NewGuid().ToString("N")
    );

    private string Home => Path.Join(_root, "home");
    private string WorkingDirectory => Path.Join(_root, "work");

    public DataFolderTests()
    {
        Directory.CreateDirectory(Home);
        Directory.CreateDirectory(WorkingDirectory);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch
        {
            /* best effort */
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("relative/data")]
    public void MissingDefaultDataHomeIsCreated(string? xdgDataHome)
    {
        var (exitCode, _) = RunHelp(xdgDataHome);

        Assert.Equal("home/.local/share/TypeWhisper", CreatedDataFolders());
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public void MissingXdgDataHomeIsCreated()
    {
        Directory.CreateDirectory(Path.Join(Home, ".local", "share"));

        var (exitCode, _) = RunHelp(Path.Join(_root, "xdg", "data"));

        Assert.Equal("xdg/data/TypeWhisper", CreatedDataFolders());
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public void DataHomeThatCannotBeCreatedIsReported()
    {
        var file = Path.Join(_root, "file");
        File.WriteAllText(file, "");

        var (exitCode, output) = RunHelp(Path.Join(file, "data"));

        Assert.Equal("", CreatedDataFolders());
        Assert.Equal(1, exitCode);
        Assert.Contains($"could not create its data folder '{file}/data/TypeWhisper'", output);
        Assert.DoesNotContain("Unhandled exception", output);
    }

    // It may run while an older version still uses the profile, and an existing data folder would
    // keep the next real start from moving it.
    [Fact]
    public void CommandLineUseLeavesAMisplacedProfileForTheNextStart()
    {
        Directory.CreateDirectory(Path.Join(Home, "TypeWhisper", "Data"));
        File.WriteAllText(
            Path.Join(Home, "TypeWhisper", "settings.json"),
            "{\"toggleHotkey\": \"F9\", \"autoPaste\": true}"
        );

        var (exitCode, _) = RunHelp(null);

        Assert.Equal("home/TypeWhisper", CreatedDataFolders());
        Assert.Equal(0, exitCode);
    }

    private string CreatedDataFolders() =>
        string.Join(
            ", ",
            Directory.GetDirectories(_root, "TypeWhisper", SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(_root, path))
        );

    private (int ExitCode, string Output) RunHelp(string? xdgDataHome)
    {
        var start = new ProcessStartInfo(Path.Join(AppContext.BaseDirectory, "typewhisper"), "--help")
        {
            WorkingDirectory = WorkingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            Environment = { ["HOME"] = Home },
        };
        start.Environment.Remove("XDG_DATA_HOME");
        if (xdgDataHome is not null)
        {
            start.Environment["XDG_DATA_HOME"] = xdgDataHome;
        }

        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output + error.GetAwaiter().GetResult());
    }
}
