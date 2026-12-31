using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Plugin.Script;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.Integration.Tests;

public sealed class DictationOrchestratorAutoEnterTests
{
    [Theory]
    [InlineData(ProfileAutoEnterMode.SpokenCommand, "hello there", "hello there", 0)]
    [InlineData(ProfileAutoEnterMode.SpokenCommand, "hello there press enter", "hello there", 1)]
    [InlineData(ProfileAutoEnterMode.Never, "hello there press enter", "hello there press enter", 0)]
    [InlineData(ProfileAutoEnterMode.Always, "hello there", "hello there", 1)]
    [InlineData(ProfileAutoEnterMode.Always, "hello there press enter", "hello there", 1)]
    [Trait("Category", "Integration")]
    public Task Dictation_PressesEnterAccordingToTheMatchedProfile(
        ProfileAutoEnterMode mode, string transcript, string expectedText, int expectedEnters)
    {
        return BoundedTest.RunAsync(async () =>
        {
            await using var fixture = CreateFixture(mode);

            var result = await DictateAsync(fixture, transcript);

            Assert.Equal("ready", result.Status);
            Assert.Equal(expectedText, result.Text);
            Assert.Equal(expectedEnters, fixture.InsertionPlatform.EnterCount);
        });
    }

    [Theory]
    [InlineData(SpokenFormattingStrategy.Automatic, CleanupLevel.None, "How are you? Press enter.", "How are you?", "How are you? ", 1)]
    [InlineData(SpokenFormattingStrategy.NativeOnly, CleanupLevel.None, "How are you? New line.", "How are you?\n", "How are you?\n", 0)]
    [InlineData(SpokenFormattingStrategy.Automatic, CleanupLevel.None, "Hello there new line", "Hello there\n", "Hello there\n", 0)]
    [InlineData(SpokenFormattingStrategy.FallbackOnly, CleanupLevel.None, "Hello there new paragraph", "Hello there\n\n", "Hello there\n\n", 0)]
    [InlineData(SpokenFormattingStrategy.Automatic, CleanupLevel.None, "Hello there, new line.", "Hello there\n", "Hello there\n", 0)]
    [InlineData(SpokenFormattingStrategy.Automatic, CleanupLevel.None, "Hello new line press enter", "Hello\n", "Hello\n", 1)]
    [InlineData(SpokenFormattingStrategy.FallbackOnly, CleanupLevel.Light, "Hello new line press enter", "Hello\n", "Hello\n", 1)]
    [InlineData(SpokenFormattingStrategy.Automatic, CleanupLevel.Light, "Hello there new paragraph", "Hello there\n\n", "Hello there\n\n", 0)]
    [InlineData(SpokenFormattingStrategy.Automatic, CleanupLevel.Light, "Hello new line! Press enter.", "Hello\n", "Hello\n", 1)]
    [InlineData(SpokenFormattingStrategy.Automatic, CleanupLevel.Light, "Hello new paragraph!", "Hello\n\n", "Hello\n\n", 0)]
    [Trait("Category", "Integration")]
    public Task Dictation_KeepsSentenceEndingsAndSpokenBreaksAroundCommands(
        SpokenFormattingStrategy strategy, CleanupLevel cleanup, string transcript, string expectedText,
        string expectedInsertion, int expectedEnters)
    {
        return BoundedTest.RunAsync(async () =>
        {
            await using var fixture = CreateFixture(ProfileAutoEnterMode.SpokenCommand, cleanup: cleanup);
            fixture.Settings.Update(current => current with { SpokenFormattingStrategy = strategy });

            var result = await DictateAsync(fixture, transcript);
            var processed = await fixture.Orchestrator.ProcessTextAsync(
                new TextProcessingRequest(transcript, ProfileId: "chat"));

            Assert.Equal("ready", result.Status);
            Assert.Equal(expectedText, result.Text);
            Assert.Equal(expectedText, processed.Text);
            Assert.Contains(expectedInsertion, fixture.InsertionPlatform.ClipboardWrites);
            Assert.Equal(expectedEnters, fixture.InsertionPlatform.EnterCount);
        });
    }

    [Fact]
    [Trait("Category", "Integration")]
    public Task Always_DoesNotSubmitWhenAPostProcessingStepFailed()
    {
        return BoundedTest.RunAsync(async () =>
        {
            await using var fixture = CreateFixture(ProfileAutoEnterMode.Always, new FailingStepPipeline());

            var result = await DictateAsync(fixture, "hello there");

            Assert.Equal("hello there", result.Text);
            Assert.Equal(0, fixture.InsertionPlatform.EnterCount);
        });
    }

    [Theory]
    [InlineData("hello there", "exit 0", 1)]
    [InlineData("hello there", "exit 1", 0)]
    [InlineData("hello there press enter", "exit 1", 1)]
    [Trait("Category", "Integration")]
    public Task Always_DoesNotSubmitWhenAScriptFailed(string transcript, string secondScriptEnd, int expectedEnters)
    {
        return BoundedTest.RunAsync(async () =>
        {
            await using var fixture = CreateFixture(ProfileAutoEnterMode.Always);
            await AddScriptsAsync(fixture, "sed s/hello/goodbye/", $"cat; {secondScriptEnd}");

            var result = await DictateAsync(fixture, transcript);

            Assert.Equal("goodbye there", result.Text);
            Assert.Equal(expectedEnters, fixture.InsertionPlatform.EnterCount);
        });
    }

    [Theory]
    [InlineData("exit 0", true)]
    [InlineData("exit 1", false)]
    [Trait("Category", "Integration")]
    public Task ProcessText_ReportsAFailedScriptAndKeepsTheText(string secondScriptEnd, bool expectedSucceeded)
    {
        return BoundedTest.RunAsync(async () =>
        {
            await using var fixture = CreateFixture(ProfileAutoEnterMode.Always);
            await AddScriptsAsync(fixture, "sed s/hello/goodbye/", $"cat; {secondScriptEnd}");

            var result = await fixture.Orchestrator.ProcessTextAsync(
                new TextProcessingRequest("hello there", ProfileId: "chat"));

            Assert.Equal("goodbye there", result.Text);
            var step = Assert.Single(result.Steps, step => step.Name == "Plugin(400)");
            Assert.True(step.Changed);
            Assert.Equal(expectedSucceeded, step.Succeeded);
        });
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [Trait("Category", "Integration")]
    public Task Always_DoesNotSubmitWhenCleanupFellBackToLight(bool providerFails, int expectedEnters)
    {
        return BoundedTest.RunAsync(async () =>
        {
            await using var fixture = CreateFixture(ProfileAutoEnterMode.Always, cleanup: CleanupLevel.Medium);
            fixture.Settings.Update(current => current with
            {
                DefaultLlmProvider = "plugin:integration.scripted-llm:scripted-llm-model",
            });
            if (providerFails)
                fixture.Llm.Failure = new InvalidOperationException("provider failed");
            else
                fixture.Llm.EnqueueStream("Hello there.");

            var result = await DictateAsync(fixture, "hello there");

            Assert.False(string.IsNullOrWhiteSpace(result.Text));
            Assert.Equal(expectedEnters, fixture.InsertionPlatform.EnterCount);
        });
    }

    [Theory]
    [InlineData(ProfileAutoEnterMode.SpokenCommand, "hello there")]
    [InlineData(ProfileAutoEnterMode.Never, "hello there press enter")]
    [Trait("Category", "Integration")]
    public Task ProcessText_HandlesPressEnterLikeDictation(ProfileAutoEnterMode mode, string expectedText)
    {
        return BoundedTest.RunAsync(async () =>
        {
            await using var fixture = CreateFixture(mode);

            var result = await fixture.Orchestrator.ProcessTextAsync(
                new TextProcessingRequest("hello there press enter", ProfileId: "chat"));

            Assert.Equal(expectedText, result.Text);
        });
    }

    private static OrchestratorCompositionFixture CreateFixture(
        ProfileAutoEnterMode mode, IPostProcessingPipeline? pipeline = null, CleanupLevel? cleanup = null)
    {
        var fixture = new OrchestratorCompositionFixture(focusedApp: ("chat-app", "Chat"), pipeline: pipeline);
        fixture.Settings.Update(current => current.WithLanguageHints(["en"]));
        fixture.Provider.GetRequiredService<IProfileService>().AddProfile(new Profile
        {
            Id = "chat", Name = "Chat", ProcessNames = ["chat-app"], AutoEnterMode = mode,
            CleanupLevelOverride = cleanup,
        });
        return fixture;
    }

    private static async Task AddScriptsAsync(OrchestratorCompositionFixture fixture, params string[] commands)
    {
        var plugin = new ScriptPlugin();
        await plugin.ActivateAsync(new PluginHostServices(
            plugin.PluginId,
            AppContext.BaseDirectory,
            fixture.Provider.GetRequiredService<IActiveWindowService>(),
            fixture.EventBus,
            fixture.Provider.GetRequiredService<IProfileService>()));
        plugin.Service!.ReplaceAll(commands.Select(command => new ScriptEntry { Name = command, Command = command }));
        PluginManagerTestAccess.SetPostProcessors(fixture.PluginManager, [plugin]);
    }

    private static async Task<DictationSessionResult> DictateAsync(OrchestratorCompositionFixture fixture, string transcript)
    {
        fixture.Plugin.EnqueueText(transcript);
        var sessionId = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync());
        Assert.True(sessionId > 0);
        fixture.FeedNonSilentAudio();
        var resultTask = fixture.WaitForResultAsync(sessionId);
        await BoundedTest.WaitAsync(fixture.Orchestrator.StopAsync());
        return await BoundedTest.WaitAsync(resultTask);
    }

    private sealed class FailingStepPipeline : IPostProcessingPipeline
    {
        public async Task<PostProcessingResult> ProcessAsync(string rawText, PipelineOptions options, CancellationToken ct = default)
        {
            var result = await new PostProcessingPipeline().ProcessAsync(rawText, options, ct);
            return result with
            {
                Steps = [.. result.Steps, new PostProcessingStepResult(PostProcessingStepNames.Llm, false, false, "provider failed")],
            };
        }
    }
}
