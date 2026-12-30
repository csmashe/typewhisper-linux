using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class CommandOutputTests
{
    [Theory]
    [InlineData("status")]
    [InlineData("record start")]
    [InlineData("record stop")]
    [InlineData("--page history")]
    [InlineData("--minimized")]
    [InlineData("--help")]
    [InlineData("unknown-command")]
    public async Task CommandsLeaveTheBootLogAndStandardOutputAlone(string arguments)
    {
        var home = Directory.CreateTempSubdirectory("tw-output-").FullName;
        try
        {
            var data = Path.Join(home, "data");
            var logs = Directory.CreateDirectory(Path.Join(data, "TypeWhisper", "Logs"));
            var boot = Path.Join(logs.FullName, "boot.log");
            await File.WriteAllTextAsync(boot, "running instance");
            var runtime = Path.Join(home, "runtime");
            var sockets = Directory.CreateDirectory(Path.Join(runtime, "typewhisper"));
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(Path.Join(sockets.FullName, "control.sock")));
            listener.Listen(1);

            var start = new ProcessStartInfo(Path.Join(AppContext.BaseDirectory, "typewhisper"), arguments)
            {
                WorkingDirectory = home,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                Environment = { ["HOME"] = home, ["XDG_DATA_HOME"] = data, ["XDG_RUNTIME_DIR"] = runtime },
            };
            start.Environment.Remove("DISPLAY");
            start.Environment.Remove("WAYLAND_DISPLAY");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var child = Process.Start(start)!;
            try
            {
                var output = child.StandardOutput.ReadToEndAsync(timeout.Token);
                if (arguments is not ("--help" or "unknown-command"))
                {
                    using var peer = await listener.AcceptAsync(timeout.Token);
                    if (arguments != "--minimized")
                    {
                        await using var stream = new NetworkStream(peer);
                        using var reader = new StreamReader(stream);
                        Assert.NotNull(await reader.ReadLineAsync(timeout.Token));
                        await stream.WriteAsync("{\"ok\":true,\"state\":\"idle\"}\n"u8.ToArray(), timeout.Token);
                    }
                }

                await child.WaitForExitAsync(timeout.Token);
                Assert.Equal(arguments == "unknown-command" ? 2 : 0, child.ExitCode);
                var text = await output;
                switch (arguments)
                {
                    case "--help":
                        Assert.StartsWith("Usage:", text);
                        break;
                    case "status" or "record start" or "record stop":
                        using (var json = JsonDocument.Parse(text))
                            Assert.True(json.RootElement.GetProperty("ok").GetBoolean());
                        break;
                    default:
                        Assert.Empty(text);
                        break;
                }

                Assert.Equal("running instance", await File.ReadAllTextAsync(boot, timeout.Token));
            }
            finally
            {
                if (!child.HasExited)
                    child.Kill();
            }
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }
}
