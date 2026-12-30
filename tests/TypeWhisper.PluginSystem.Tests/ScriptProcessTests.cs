using Moq;
using TypeWhisper.Linux.Services;
using TypeWhisper.Plugin.Script;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.PluginSDK.Processes;
using TypeWhisper.ProcessTestChild;
using TypeWhisper.Tests;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class ScriptProcessTests : IDisposable
{
    private readonly string _directory =
        TestPaths.CreateTempDirectory("script-process");

    [Fact]
    public async Task RunScriptsAsync_handles_output_pressure_before_large_stdin()
    {
        var host = new Mock<IPluginHostServices>();
        host.SetupGet(value => value.PluginDataDirectory).Returns(_directory);
        host.SetupGet(value => value.Processes).Returns(new ProcessRunner());
        var service = new ScriptService(host.Object);
        service.AddScript(
            new ScriptEntry
            {
                Name = "pressure",
                Shell = "bash",
                Command =
                    $"dotnet \"{typeof(ProcessTestChildMarker).Assembly.Location}\" pressure 131072",
            }
        );
        var input = new string('i', 1024 * 1024);

        var result = await service.RunScriptsAsync(
            input,
            new PostProcessingContext
            {
                ActiveAppName = "Editor",
                SourceLanguage = "en",
                ProfileName = "Default",
            },
            CancellationToken.None
        );

        Assert.StartsWith(new string('x', 1024), result);
        Assert.Contains($"{input.Length}:", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("bash", "sed 's/hunter2/[removed]/'; exit 1")]
    [InlineData("bash", "exit 3")]
    [InlineData("bash", "typewhisper-no-such-command")]
    [InlineData("bash", "kill -KILL $$")]
    [InlineData("bash", "sleep 30")]
    [InlineData("pwsh", "not installed")]
    public async Task RunScriptsAsync_reports_a_failed_script_and_keeps_the_others(string shell, string command)
    {
        var service = CreateService(
            new ScriptEntry { Name = "A", Command = "sed s/one/1/" },
            new ScriptEntry { Name = "B", Shell = shell, Command = command },
            new ScriptEntry { Name = "C", Command = "sed s/two/2/" });
        var failures = new List<string>();

        var result = await service.RunScriptsAsync(
            "one two hunter2", new PostProcessingContext { ReportFailure = failures.Add }, CancellationToken.None);

        Assert.Equal("1 2 hunter2", result);
        Assert.Equal(["Script 'B' failed."], failures);
    }

    [Fact]
    public async Task RunScriptsAsync_reports_nothing_when_all_scripts_succeed()
    {
        var service = CreateService(
            new ScriptEntry { Name = "A", Command = "sed s/one/1/; echo note >&2" },
            new ScriptEntry { Name = "B", Command = "exit 1", IsEnabled = false });
        var failures = new List<string>();

        var result = await service.RunScriptsAsync(
            "one", new PostProcessingContext { ReportFailure = failures.Add }, CancellationToken.None);

        Assert.Equal("1", result);
        Assert.Empty(failures);
    }

    // Uses real processes, except that pwsh is never installed.
    private ScriptService CreateService(params ScriptEntry[] scripts)
    {
        var runner = new ProcessRunner();
        var processes = new Mock<IPluginProcessSupervisor>();
        processes
            .Setup(value => value.RunOneShotAsync(
                It.IsAny<ProcessCommand>(), It.IsAny<ProcessOneShotOptions>(), It.IsAny<CancellationToken>()))
            .Returns((ProcessCommand command, ProcessOneShotOptions options, CancellationToken ct) =>
                runner.RunOneShotAsync(
                    command.FileName == "pwsh" ? command with { FileName = "typewhisper-no-such-shell" } : command,
                    options, ct));
        var host = new Mock<IPluginHostServices>();
        host.SetupGet(value => value.PluginDataDirectory).Returns(_directory);
        host.SetupGet(value => value.Processes).Returns(processes.Object);
        var service = new ScriptService(host.Object);
        service.ReplaceAll(scripts);
        return service;
    }

    public void Dispose()
    {
        TestPaths.DeleteDirectory(_directory);
    }
}
