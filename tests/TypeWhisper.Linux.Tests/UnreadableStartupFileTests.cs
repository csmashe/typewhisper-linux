using System.Diagnostics;
using System.Runtime.Versioning;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.Linux.Tests;

/// <summary>Starts the real app, without a display, on a profile holding a file it cannot open.</summary>
[SupportedOSPlatform("linux")]
public sealed class UnreadableStartupFileTests : IDisposable
{
    private const string Content = "synthetic content";

    private readonly string _root = TestPaths.CreateTempDirectory("tw-unreadable");
    private readonly string _dataDir;

    public UnreadableStartupFileTests()
    {
        _dataDir = Path.Join(_root, "data", "TypeWhisper");
        Directory.CreateDirectory(Path.Join(_dataDir, "Data"));
    }

    public void Dispose() => TestPaths.DeleteDirectory(_root);

    [Theory]
    [InlineData("settings.json")]
    [InlineData("settings.json.bak")]
    [InlineData("Data/profiles.json")]
    [InlineData("Data/snippets.json")]
    [InlineData("Data/prompt-actions.json")]
    public async Task Startup_names_the_file_leaves_it_alone_and_exits(string relativePath)
    {
        if (Environment.IsPrivilegedProcess)
        {
            return; // Root can open any file.
        }

        var path = Path.Join(_dataDir, relativePath);
        await File.WriteAllTextAsync(path, Content);
        File.SetUnixFileMode(path, UnixFileMode.None);

        var (exitCode, error) = await StartAsync();

        Assert.True(exitCode == 1, $"Exit code {exitCode}: {error}");
        Assert.Contains(path, error);
        Assert.DoesNotContain("Unhandled exception", error);
        Assert.Equal(UnixFileMode.None, File.GetUnixFileMode(path));
        File.SetUnixFileMode(path, UnixFileMode.UserRead);
        Assert.Equal(Content, await File.ReadAllTextAsync(path));
        Assert.Empty(Directory.GetFiles(_dataDir, "*.broken-*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Startup_names_a_folder_in_place_of_the_settings_file()
    {
        var path = Path.Join(_dataDir, "settings.json");
        Directory.CreateDirectory(path);

        var (exitCode, error) = await StartAsync();

        Assert.True(exitCode == 1, $"Exit code {exitCode}: {error}");
        Assert.Contains(path, error);
        Assert.True(Directory.Exists(path));
    }

    private async Task<(int ExitCode, string Error)> StartAsync()
    {
        var runtimeDir = Path.Join(_root, "run");
        Directory.CreateDirectory(runtimeDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var start = new ProcessStartInfo("dotnet", [typeof(Program).Assembly.Location, "--minimized"])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            Environment =
            {
                ["HOME"] = _root,
                ["XDG_DATA_HOME"] = Path.Join(_root, "data"),
                ["XDG_CONFIG_HOME"] = Path.Join(_root, "config"),
                ["XDG_CACHE_HOME"] = Path.Join(_root, "cache"),
                ["XDG_RUNTIME_DIR"] = runtimeDir,
                ["DBUS_SESSION_BUS_ADDRESS"] = "unix:path=" + Path.Join(runtimeDir, "no-bus"),
            },
        };
        start.Environment.Remove("DISPLAY");
        start.Environment.Remove("WAYLAND_DISPLAY");

        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            await output;
            return (process.ExitCode, await error);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
    }
}
