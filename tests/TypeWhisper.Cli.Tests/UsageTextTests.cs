using System.Text.RegularExpressions;
using TypeWhisper.Cli.Models;
using TypeWhisper.Cli.Output;
using Xunit;

namespace TypeWhisper.Cli.Tests;

public sealed partial class UsageTextTests
{
    [Fact]
    public void Print_uses_distinct_cli_command_name()
    {
        var originalOut = Console.Out;
        using var writer = new StringWriter();

        try
        {
            Console.SetOut(writer);
            UsageText.Print();
        }
        finally
        {
            Console.SetOut(originalOut);
        }

        var output = writer.ToString();
        var exampleLines = output
            .Split(Environment.NewLine)
            .Select(line => line.TrimStart())
            .Where(line => line.StartsWith("typewhisper", StringComparison.Ordinal))
            .ToArray();

        Assert.Contains("Usage: typewhisper-cli <command> [options]", output);
        Assert.DoesNotContain("--port", output, StringComparison.Ordinal);
        Assert.Contains("Treat remaining arguments as file operands", output);
        Assert.Contains("Exit codes:", output);
        Assert.Contains("--no-corrections", output);
        Assert.Contains("no CLI time limit", output);
        Assert.Contains("Ctrl+C", output);
        Assert.Contains("history", output);
        Assert.Contains("dictation result", output);
        Assert.Contains(
            "mkdir -p ~/.local/share/bash-completion/completions" + Environment.NewLine
                + "  typewhisper-cli completions bash > ~/.local/share/bash-completion/completions/typewhisper-cli",
            output);
        var whisperExamples = exampleLines.Where(line => line.Contains("--engine whisper-cpp", StringComparison.Ordinal))
            .Select(line => CliOptions.Parse(line.Split(' ')[1..])).ToList();
        Assert.All(whisperExamples, options => Assert.Null(options.ErrorMessage));
        Assert.Contains(whisperExamples, options => options is { Command: "models", Action: "load", Model: "tiny" });
        Assert.Contains(whisperExamples, options => options is { Command: "transcribe", Model: "tiny", AwaitDownload: true });
        Assert.NotEmpty(exampleLines);
        Assert.All(
            exampleLines,
            line => Assert.StartsWith("typewhisper-cli ", line, StringComparison.Ordinal)
        );
        Assert.DoesNotMatch(BareCommandNameRegex(), output);
    }

    [GeneratedRegex(@"(?m)(?:^|\s)typewhisper(?=\s)", RegexOptions.CultureInvariant)]
    private static partial Regex BareCommandNameRegex();
}
