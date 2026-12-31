using System.Net.Sockets;
using System.Text;
using TypeWhisper.Linux.Cli.Commands;
using TypeWhisper.Linux.Services.Ipc;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class LongSocketPathTests
{
    // "/typewhisper/control.sock" adds 25 bytes to the runtime folder.
    [Theory]
    [InlineData('x', 82, true)]
    [InlineData('x', 83, false)]
    [InlineData('é', 81, true)]
    [InlineData('é', 83, false)]
    public void LimitCountsUtf8BytesAndMatchesTheRuntime(char filler, int folderBytes, bool fits)
    {
        var folder = Fill("/tmp/a/", filler, folderBytes);
        var path = Path.Join(folder, "typewhisper", "control.sock");

        var reason = SocketPathResolver.DescribeTooLongPath(path);

        if (fits)
        {
            Assert.Null(reason);
            _ = new UnixDomainSocketEndPoint(path);
            return;
        }

        Assert.Contains($"{folder} (XDG_RUNTIME_DIR)", reason);
        Assert.Contains("at most 82 bytes", reason);
        Assert.Throws<ArgumentOutOfRangeException>(() => new UnixDomainSocketEndPoint(path));
    }

    [Fact]
    public void DataFolderIsNamedWithoutARuntimeFolder()
    {
        var folder = "/home/" + new string('x', 100) + "/.local/share/TypeWhisper";

        var reason = SocketPathResolver.DescribeTooLongPath(Path.Join(folder, "Runtime", "control.sock"));

        Assert.Contains($"{folder} (the data folder", reason);
    }

    [Theory]
    [InlineData("status", 82, false)]
    [InlineData("status", 83, true)]
    [InlineData("toggle", 82, false)]
    [InlineData("toggle", 83, true)]
    public void CommandsNameTheTooLongFolder(string command, int folderBytes, bool tooLong)
    {
        var root = $"/tmp/tw{Guid.NewGuid().ToString("N")[..8]}";
        var folder = Fill(root + "/", 'x', folderBytes);
        var originalFolder = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        var originalError = Console.Error;
        using var error = new StringWriter();
        try
        {
            Directory.CreateDirectory(folder);
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", folder);
            Console.SetError(error);

            Assert.Equal(2, command == "status" ? StatusCommand.Run() : RecordCommand.Run(command));
        }
        finally
        {
            Console.SetError(originalError);
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", originalFolder);
            Directory.Delete(root, recursive: true);
        }

        if (tooLong)
        {
            Assert.Contains($"{folder} (XDG_RUNTIME_DIR)", error.ToString());
        }
        else
        {
            Assert.Equal("typewhisper: not running", error.ToString().TrimEnd());
        }
    }

    private static string Fill(string start, char filler, int bytes)
    {
        var count = (bytes - Encoding.UTF8.GetByteCount(start)) / Encoding.UTF8.GetByteCount([filler]);
        return start + new string(filler, count);
    }
}
