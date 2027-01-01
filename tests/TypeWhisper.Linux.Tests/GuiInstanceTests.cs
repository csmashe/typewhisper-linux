using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using TypeWhisper.Linux.Cli;
using TypeWhisper.Linux.Services.Ipc;
using TypeWhisper.Linux.Services.UserData;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class GuiInstanceTests : IDisposable
{
    private readonly string _directory = TestPaths.CreateTempDirectory("gui");
    private string SocketPath => Path.Join(_directory, "control.sock");
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(10));

    public void Dispose()
    {
        _deadline.Cancel();
        _deadline.Dispose();
        TestPaths.DeleteDirectory(_directory);
    }

    [Theory]
    [InlineData("")]
    [InlineData("--page history")]
    [InlineData("--minimized")]
    public async Task RelaunchWaitsThroughBothPhasesOfShutdown(string command)
    {
        using var launch = new GuiInstance(SocketPath, _directory);
        Task<int?> pending;
        using (var owner = new GuiInstance(SocketPath, _directory))
        {
            Assert.Null(owner.ForwardOrStart(CommandLineParser.Parse([]), _deadline.Token));
            using (var listener = Listen())
            {
                owner.SetAccepting(true);
                owner.SetAccepting(false);

                pending = LaunchAsync(launch, command);
                await Task.Delay(200, _deadline.Token);
                Assert.False(listener.Poll(0, SelectMode.SelectRead));
                Assert.False(pending.IsCompleted);
            }
            await Task.Delay(200, _deadline.Token);
            Assert.False(pending.IsCompleted);
        }

        Assert.Null(await pending);
    }

    [Fact]
    public async Task SocketDisposalAloneDoesNotAllowASecondStartup()
    {
        using var launch = new GuiInstance(SocketPath, _directory);
        Task<int?> pending;
        using (var owner = new GuiInstance(SocketPath, _directory))
        {
            Assert.Null(owner.ForwardOrStart(CommandLineParser.Parse([]), _deadline.Token));
            using (Listen())
            {
                owner.SetAccepting(true);
                owner.SetAccepting(false);
            }

            pending = LaunchAsync(launch, "--page history");
            await Task.Delay(200, _deadline.Token);
            Assert.False(pending.IsCompleted);
        }

        Assert.Null(await pending);
    }

    [Theory]
    [InlineData("")]
    [InlineData("--page history")]
    [InlineData("--minimized")]
    public async Task ConcurrentLaunchWaitsForStartupThenForwardsOnce(string command)
    {
        using var owner = new GuiInstance(SocketPath, _directory);
        Assert.Null(owner.ForwardOrStart(CommandLineParser.Parse([]), _deadline.Token));
        using var launch = new GuiInstance(SocketPath, _directory);
        var pending = LaunchAsync(launch, command);
        await Task.Delay(200, _deadline.Token);
        Assert.False(pending.IsCompleted);

        using var listener = Listen();
        owner.SetAccepting(true);
        using var peer = await listener.AcceptAsync(_deadline.Token);
        await using var stream = new NetworkStream(peer);
        using var reader = new StreamReader(stream);
        var request = await reader.ReadLineAsync(_deadline.Token);
        switch (command)
        {
            case "--minimized":
                Assert.Null(request);
                break;
            case "":
                Assert.Equal("toggle", request);
                await stream.WriteAsync("ok\n"u8.ToArray(), _deadline.Token);
                break;
            default:
            {
                using var document = JsonDocument.Parse(request!);
                Assert.Equal("settings.open", document.RootElement.GetProperty("cmd").GetString());
                Assert.Equal("history", document.RootElement.GetProperty("page").GetString());
                await stream.WriteAsync("{\"ok\":true}\n"u8.ToArray(), _deadline.Token);
                break;
            }
        }

        Assert.Equal(0, await pending);
        Assert.False(listener.Poll(0, SelectMode.SelectRead));
    }

    private Task<int?> LaunchAsync(GuiInstance launch, string command) =>
        Task.Run(() => launch.ForwardOrStart(
            CommandLineParser.Parse(command.Split(' ', StringSplitOptions.RemoveEmptyEntries)), _deadline.Token));

    [Theory]
    [InlineData("")]
    [InlineData("--page history")]
    [InlineData("--minimized")]
    public async Task MissingSocketOnARunningInstanceFailsClosedWithoutWaitingForExit(string command)
    {
        using var owner = new GuiInstance(SocketPath, _directory);
        Assert.Null(owner.ForwardOrStart(CommandLineParser.Parse([]), _deadline.Token));
        owner.SetAccepting(true);
        using var launch = new GuiInstance(SocketPath, _directory);
        await Assert.ThrowsAsync<IOException>(() => LaunchAsync(launch, command).WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Theory]
    [InlineData("", 100)]
    [InlineData("--page history", 100)]
    [InlineData("--minimized", 100)]
    [InlineData("", 3900)]
    public async Task RunningInstanceWithATooLongSocketPathIsExplained(string command, int folderNameLength)
    {
        var folder = Path.Join("/nonexistent", new string('x', folderNameLength));
        using var owner = new GuiInstance(Path.Join(folder, "typewhisper", "control.sock"), _directory);
        Assert.Null(owner.ForwardOrStart(CommandLineParser.Parse([]), _deadline.Token));
        owner.SetAccepting(true);
        using var launch = new GuiInstance(SocketPath, _directory);

        var originalError = Console.Error;
        await using var error = new StringWriter();
        Console.SetError(error);
        try
        {
            Assert.Equal(1, await LaunchAsync(launch, command));
        }
        finally
        {
            Console.SetError(originalError);
        }

        Assert.Contains($"{folder} (XDG_RUNTIME_DIR)", error.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("--page history")]
    public async Task ShutdownDuringHandoffDoesNotSwallowTheLaunch(string command)
    {
        using var launch = new GuiInstance(SocketPath, _directory);
        Task<int?> pending;
        using (var owner = new GuiInstance(SocketPath, _directory))
        {
            Assert.Null(owner.ForwardOrStart(CommandLineParser.Parse([]), _deadline.Token));
            using (var listener = Listen())
            {
                owner.SetAccepting(true);
                pending = LaunchAsync(launch, command);
                using var peer = await listener.AcceptAsync(_deadline.Token);
                await using var stream = new NetworkStream(peer);
                using var reader = new StreamReader(stream);
                Assert.NotNull(await reader.ReadLineAsync(_deadline.Token));
                owner.SetAccepting(false);
                var response = command == "" ? "ok\n" : "{\"ok\":true}\n";
                await stream.WriteAsync(Encoding.UTF8.GetBytes(response), _deadline.Token);
            }
            await Task.Delay(200, _deadline.Token);
            Assert.False(pending.IsCompleted);
        }

        Assert.Null(await pending);
    }

    [Fact]
    public async Task FallbackLockSurvivesResetOfTheRuntimeDirectory()
    {
        var fallback = Directory.CreateDirectory(Path.Join(_directory, "Runtime")).FullName;
        var path = Path.Join(fallback, "control.sock");
        using var owner = new GuiInstance(path, _directory);
        Assert.Null(owner.ForwardOrStart(CommandLineParser.Parse([]), _deadline.Token));
        var reset = new LocalDataResetService(_directory);
        reset.RequestReset(new LocalDataResetOptions(false));
        Assert.Equal(StartupResetStatus.Completed, reset.FinishPendingReset().Status);
        Assert.False(Directory.Exists(fallback));
        Directory.CreateDirectory(fallback);

        using var launch = new GuiInstance(path, _directory);
        var pending = LaunchAsync(launch, "--page history");
        await Task.Delay(200, _deadline.Token);
        Assert.False(pending.IsCompleted);
        // ReSharper disable once DisposeOnUsingVariable -- Simulate process exit after opening the contender on the post-reset path.
        owner.Dispose();
        Assert.Null(await pending);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LaunchUsesTheSocketAddressOfTheLockOwner(bool ownerMovedItsSocket)
    {
        var otherSocket = Path.Join(_directory, "other", "control.sock");
        using var owner = new GuiInstance(ownerMovedItsSocket ? otherSocket : SocketPath, _directory);
        Assert.Null(owner.ForwardOrStart(CommandLineParser.Parse([]), _deadline.Token));
        using var launch = new GuiInstance(otherSocket, _directory);
        var pending = LaunchAsync(launch, "");
        using var listener = Listen();
        owner.SetAccepting(true, ownerMovedItsSocket ? SocketPath : null);

        using var peer = await listener.AcceptAsync(_deadline.Token);
        await using var stream = new NetworkStream(peer);
        using var reader = new StreamReader(stream);
        Assert.Equal("toggle", await reader.ReadLineAsync(_deadline.Token));
        await stream.WriteAsync("ok\n"u8.ToArray(), _deadline.Token);
        Assert.Equal(0, await pending);
    }

    [Fact]
    public void ResetRelaunchDoesNotToggleDictationIfAnotherLaunchWins()
    {
        Assert.Equal(CliActionKind.LaunchGui, CommandLineParser.Parse([], relaunched: true).Kind);
        Assert.Equal(CliActionKind.BareToggle, CommandLineParser.Parse([]).Kind);
    }

    [Fact]
    public async Task KernelReleasesLifetimeLockWhenOwnerIsKilled()
    {
        var path = Path.Join(_directory, GuiInstance.LockFileName);
        // --no-fork leaves the shell itself holding the descriptor through exec.
        var start = new ProcessStartInfo("flock")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            ArgumentList = { "--no-fork", path, "/bin/sh", "-c", "printf C > \"$1\"; echo ready; read stop", "owner", path },
            Environment = { ["HOME"] = _directory, ["XDG_RUNTIME_DIR"] = _directory },
        };
        using var child = Process.Start(start)!;
        try
        {
            Assert.Equal("ready", await child.StandardOutput.ReadLineAsync(_deadline.Token));
            using var launch = new GuiInstance(SocketPath, _directory);
            var pending = LaunchAsync(launch, "--page history");
            await Task.Delay(200, _deadline.Token);
            Assert.False(pending.IsCompleted);
            child.Kill();
            await child.WaitForExitAsync(_deadline.Token);
            Assert.Null(await pending);
            Assert.True(File.Exists(path));
        }
        finally
        {
            if (!child.HasExited)
                child.Kill();
        }
    }

    private Socket Listen()
    {
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(SocketPath));
        listener.Listen(8);
        return listener;
    }
}
