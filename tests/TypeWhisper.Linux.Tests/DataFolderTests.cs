using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using Xunit;

namespace TypeWhisper.Linux.Tests;

/// <summary>
///     Starts the real app, because it resolves its data folder once per process. HOME and the XDG
///     variables are set for the child only.
/// </summary>
public sealed class DataFolderTests : IDisposable
{
    // Short, because a socket path is limited to 108 bytes.
    private readonly string _root = Directory.CreateTempSubdirectory("tw-").FullName;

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

    [Theory]
    [InlineData("", "toggle", "ok", 0)]
    [InlineData("--page history", "settings.open", "{\"ok\":true}", 0)]
    [InlineData("--page history", "settings.open", "{\"ok\":false,\"error\":\"busy\"}", 1)]
    public async Task GuiActionsReachTheOlderProfileSocket(string arguments, string command, string reply, int exitCode)
    {
        var profile = Path.Join(Home, "TypeWhisper");
        Directory.CreateDirectory(Path.Join(profile, "Data"));
        await File.WriteAllTextAsync(Path.Join(profile, "settings.json"), "{\"toggleHotkey\":\"F9\",\"autoPaste\":true}");
        var runtime = Directory.CreateDirectory(Path.Join(_root, "run")).FullName;
        var oldRuntime = Directory.CreateDirectory(Path.Join(profile, "Runtime")).FullName;
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(Path.Join(oldRuntime, "control.sock")));
        listener.Listen(1);
        var start = new ProcessStartInfo(Path.Join(AppContext.BaseDirectory, "typewhisper"), arguments)
        {
            WorkingDirectory = WorkingDirectory,
            Environment = { ["HOME"] = Home, ["XDG_RUNTIME_DIR"] = runtime },
        };
        start.Environment.Remove("XDG_DATA_HOME");
        start.Environment.Remove("DISPLAY");
        start.Environment.Remove("WAYLAND_DISPLAY");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var process = Process.Start(start)!;
        try
        {
            using var peer = await listener.AcceptAsync(timeout.Token);
            await using var stream = new NetworkStream(peer);
            using var reader = new StreamReader(stream);
            var request = await reader.ReadLineAsync(timeout.Token);
            Assert.NotNull(request);
            await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(reply + "\n"), timeout.Token);
            if (command == "toggle")
            {
                Assert.Equal(command, request);
            }
            else
            {
                using var json = JsonDocument.Parse(request);
                Assert.Equal(command, json.RootElement.GetProperty("cmd").GetString());
                Assert.Equal("history", json.RootElement.GetProperty("page").GetString());
            }

            await process.WaitForExitAsync(timeout.Token);
            Assert.Equal(exitCode, process.ExitCode);
            Assert.True(Directory.Exists(profile));
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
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
