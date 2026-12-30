using System.Text.Json;
using Xunit;

namespace TypeWhisper.Cli.Tests;

/// <summary>Dispatch runs against an empty XDG_CONFIG_HOME, so no discovery file exists.</summary>
public sealed class ProgramDispatchTests : IDisposable
{
    private readonly string _configHome =
        Path.Join(Path.GetTempPath(), "typewhisper-cli-dispatch-" + Guid.NewGuid().ToString("N"));
    private readonly string? _originalConfigHome =
        Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");

    public ProgramDispatchTests()
    {
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _configHome);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _originalConfigHome);
        if (Directory.Exists(_configHome))
        {
            Directory.Delete(_configHome, recursive: true);
        }
    }

    [Theory]
    [InlineData("  command-token\r\n", null, "command-token")]
    [InlineData(null, "env-token\n", "env-token")]
    [InlineData(null, "", "discovered")]
    [InlineData(null, " \t ", "discovered")]
    public async Task TokenWhitespaceIsTrimmedBeforeSending(string? flag, string? variable, string expected)
    {
        var previous = Environment.GetEnvironmentVariable("TYPEWHISPER_API_TOKEN");
        try
        {
            Environment.SetEnvironmentVariable("TYPEWHISPER_API_TOKEN", variable);
            await using var stub = new UnixHttpStub(responseBody: """{"models":[]}""");
            WriteDiscovery(stub.SocketPath);
            string[] args = flag is null ? ["models"] : ["models", "--token", flag];

            Assert.Equal("", await CaptureErrorAsync(args, 0));
            var request = await stub.FirstRequest.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("Bearer " + expected, request.Headers["Authorization"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TYPEWHISPER_API_TOKEN", previous);
        }
    }

    [Theory]
    [InlineData("private\r\nvalue")]
    [InlineData("private\tvalue")]
    [InlineData("privateö")]
    [InlineData("“private”")]
    [InlineData("   ")]
    public async Task InvalidTokenIsRejectedWithoutSendingOrEchoingIt(string token)
    {
        await using var stub = new UnixHttpStub();
        WriteDiscovery(stub.SocketPath);

        var error = await CaptureErrorAsync(["status", "--token", token]);

        Assert.Contains("token", error, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private", error);
        Assert.Equal(0, stub.RequestCount);
    }

    private void WriteDiscovery(string socketPath)
    {
        var directory = Directory.CreateDirectory(Path.Join(_configHome, "typewhisper"));
        File.WriteAllText(
            Path.Join(directory.FullName, "api-discovery.json"),
            JsonSerializer.Serialize(new { version = 2, port = 9876, token = "discovered", socket_path = socketPath }));
    }

    [Fact]
    public async Task UnknownCommand_ReportsItselfWithoutRequiringTheSocket()
    {
        var error = await CaptureErrorAsync(["typo"]);

        Assert.Contains("Unknown command: typo", error, StringComparison.Ordinal);
        Assert.DoesNotContain("socket", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task KnownCommand_ReportsTheMissingSocket()
    {
        var error = await CaptureErrorAsync(["status"], 2);

        Assert.Contains("TypeWhisper API socket not found", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("history search x --query y", "cannot be used together")]
    [InlineData("history --limit 201", "between 0 and 200")]
    [InlineData("history --offset -1", "non-negative")]
    [InlineData("dictation result abc", "positive integer")]
    [InlineData("dictation result 0", "positive integer")]
    [InlineData("dictation stop extra", "Unexpected operand")]
    [InlineData("status --no-corrections", "Option '--no-corrections' is not valid for 'status'.")]
    [InlineData("models load", "requires --engine")]
    [InlineData("models delete --engine e", "requires --model")]
    [InlineData("models unload --model m", "Option '--model' is not valid for 'models'.")]
    [InlineData("last --limit 1", "Option '--limit' is not valid for 'last'.")]
    [InlineData("history last --query x", "Option '--query' is not valid for 'history'.")]
    [InlineData("transcribe --response-format srt --json", "cannot be combined")]
    [InlineData("dictation start --workflow x", "Unknown option '--workflow'.")]
    public async Task InvalidGrammar_FailsBeforeDiscovery(string command, string message)
    {
        var error = await CaptureErrorAsync(command.Split(' '));
        Assert.Contains(message, error);
        Assert.DoesNotContain("socket", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TranscribeWithoutOperandOrRedirectedInput_FailsBeforeDiscovery()
    {
        var originalError = Console.Error;
        await using var error = new StringWriter();
        try
        {
            Console.SetError(error);
            Assert.Equal(1, await Program.RunAsync(["transcribe"], () => false));
            Assert.Contains("Provide an audio file or pipe audio to stdin.", error.ToString());
        }
        finally
        {
            Console.SetError(originalError);
        }
    }

    private static async Task<string> CaptureErrorAsync(string[] args, int expectedExitCode = 1)
    {
        var originalError = Console.Error;
        await using var writer = new StringWriter();
        try
        {
            Console.SetError(writer);
            Assert.Equal(expectedExitCode, await Program.RunAsync(args));
        }
        finally
        {
            Console.SetError(originalError);
        }

        return writer.ToString();
    }
}
