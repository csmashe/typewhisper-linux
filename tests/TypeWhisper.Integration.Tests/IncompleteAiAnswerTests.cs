// Assertion helpers take parameters only to assert on them.
// ReSharper disable ParameterOnlyUsedForPreconditionCheck.Local
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Integration.Tests.TestDoubles;
using TypeWhisper.Linux.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using Xunit;

namespace TypeWhisper.Integration.Tests;

/// <summary>An answer the AI service cut off is never used as a complete one.</summary>
public sealed class IncompleteAiAnswerTests
{
    private const string Spoken = "um hello there";
    private const string CutOff = """{"choices":[{"message":{"content":"Partial"},"finish_reason":"content_filter"}]}""";
    private const string BadGateway =
        """{"choices":[{"message":{"content":"Partial"},"finish_reason":"error","error":{"code":502,"message":"Upstream failed"}}]}""";

    private const string CutOffStream = "data: {\"choices\":[{\"delta\":{\"content\":\"Partial\"}}]}\n\n"
        + "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"content_filter\"}]}\n\ndata: [DONE]\n\n";
    private const string EmptyCutOffStream =
        "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"content_filter\"}]}\n\ndata: [DONE]\n\n";

    [Fact]
    [Trait("Category", "Integration")]
    public Task Cleanup_CutOffAnswer_InsertsTheLightText() => RunAsync(async (fixture, provider) =>
    {
        provider.Bodies.Enqueue(CutOff);

        var result = await DictateWithCleanupAsync(fixture);

        Assert.Equal("ready", result.Status);
        Assert.Equal("Um hello there", Assert.Single(fixture.InsertionPlatform.Typed).Trim());
        Assert.Equal(1, provider.Requests);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task Cleanup_TemporaryErrorInsideTheAnswer_IsRetried() => RunAsync(async (fixture, provider) =>
    {
        provider.Bodies.Enqueue(BadGateway);
        provider.Bodies.Enqueue("""{"choices":[{"message":{"content":"Clean text."},"finish_reason":"stop"}]}""");

        var result = await DictateWithCleanupAsync(fixture);

        Assert.Equal("ready", result.Status);
        Assert.Equal("Clean text.", Assert.Single(fixture.InsertionPlatform.Typed).Trim());
        Assert.Equal(2, provider.Requests);
    });

    [Theory]
    [InlineData(CutOffStream)]
    [InlineData(EmptyCutOffStream)]
    [Trait("Category", "Integration")]
    public Task PromptAction_CutOffAnswer_InsertsNothingAndKeepsTheRawText(string stream) =>
        RunAsync(async (fixture, provider) =>
        {
            provider.Bodies.Enqueue(stream);
            fixture.Provider.GetRequiredService<IPromptActionService>().AddAction(new PromptAction
            {
                Id = "prompt", Name = "Prompt", SystemPrompt = "Rewrite the input.",
            });
            fixture.Provider.GetRequiredService<IProfileService>().AddProfile(new Profile
            {
                Id = "profile", Name = "Profile", PromptActionId = "prompt",
            });

            AssertNothingInserted(fixture, provider, await DictateAsync(fixture, "profile"));
        });

    [Fact]
    [Trait("Category", "Integration")]
    public Task Translation_CutOffAnswer_InsertsNothingAndKeepsTheRawText() => RunAsync(async (fixture, provider) =>
    {
        provider.Bodies.Enqueue(CutOff);
        fixture.Settings.Update(current => current with { Language = "en", TranslationTargetLanguage = "de" });

        AssertNothingInserted(fixture, provider, await DictateAsync(fixture));
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task SpokenCommand_CutOffAfterTypedText_KeepsTheTextAndFails() => RunAsync(async (fixture, provider) =>
    {
        // Long enough to be typed before the stream ends.
        const string typed = "Waves fold the gray shore, ";
        provider.Bodies.Enqueue(CutOffStream.Replace("Partial", typed));
        fixture.Settings.Update(current => current with { CommandModeEnabled = true });

        var result = await DictateAsync(fixture, spoken: "TypeWhisper write a haiku about the sea");

        Assert.Equal("failed", result.Status);
        Assert.Equal([typed], fixture.InsertionPlatform.Typed);
        Assert.Equal(1, provider.Requests);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task TransformSelection_CutOffAnswer_KeepsTheSelection() => RunAsync(async (fixture, provider) =>
    {
        provider.Bodies.Enqueue(CutOff);
        var platform = new SelectionPlatform();
        SetField(fixture.Provider.GetRequiredService<TextInsertionService>(), "_platform", platform);
        var transform = fixture.Provider.GetRequiredService<TransformSelectionService>();
        string? warning = null;
        SetField(transform, "_showWarningDialog", new Func<string, Task>(message =>
        {
            warning = message;
            return Task.CompletedTask;
        }));

        await BoundedTest.WaitAsync(transform.ToggleAsync());
        TranscriptionPurpose? purpose = null;
        fixture.Plugin.EnqueueResult(_ =>
        {
            purpose = TranscriptionRequestContext.Purpose;
            return Task.FromResult(new PluginTranscriptionResult("make it concise", "en", 1));
        });
        fixture.FeedNonSilentAudio();
        await BoundedTest.WaitAsync(transform.ToggleAsync());

        Assert.Equal(1, provider.Requests);
        Assert.Equal(0, platform.Insertions);
        Assert.Contains("content filter", warning);
        Assert.Equal(TranscriptionPurpose.Dictation, purpose);
    });

    private static void AssertNothingInserted(
        OrchestratorCompositionFixture fixture, ChatProvider provider, DictationSessionResult result)
    {
        Assert.Equal("failed", result.Status);
        Assert.Contains("content filter", result.Message);
        Assert.Empty(fixture.InsertionPlatform.Typed);
        Assert.Empty(fixture.InsertionPlatform.ClipboardWrites);
        Assert.Equal(1, provider.Requests);
        var record = Assert.Single(fixture.History.Records);
        Assert.Equal(TranscriptionRecordStatus.ProcessingFailed, record.Status);
        Assert.Equal(Spoken, record.RawText);
        Assert.Contains("content filter", record.FailureMessage);
    }

    private static Task RunAsync(Func<OrchestratorCompositionFixture, ChatProvider, Task> body) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture(
                focusedApp: ("codex", "codex — integration"), focusedWindowId: "integration-window");
            using var provider = new ChatProvider();
            SetField(fixture.PluginManager, "_llmProviders", new List<ILlmProviderRole> { provider });
            await body(fixture, provider);
        });

    private static Task<DictationSessionResult> DictateWithCleanupAsync(OrchestratorCompositionFixture fixture)
    {
        fixture.Settings.Update(current => current with { CleanupLevel = CleanupLevel.Medium });
        return DictateAsync(fixture);
    }

    private static async Task<DictationSessionResult> DictateAsync(
        OrchestratorCompositionFixture fixture, string? profileId = null, string spoken = Spoken)
    {
        fixture.Plugin.EnqueueText(spoken);
        var sessionId = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync(profileId));
        fixture.FeedNonSilentAudio();
        var result = fixture.WaitForResultAsync(sessionId);
        await BoundedTest.WaitAsync(fixture.Orchestrator.StopAsync());
        return await result;
    }

    private static void SetField(object target, string name, object value) =>
        (target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
         ?? throw new MissingFieldException(target.GetType().FullName, name)).SetValue(target, value);
}
