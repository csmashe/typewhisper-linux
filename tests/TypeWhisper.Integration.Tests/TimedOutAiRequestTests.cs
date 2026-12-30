using System.Net;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Integration.Tests.TestDoubles;
using TypeWhisper.Linux.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.PluginSDK;
using Xunit;

namespace TypeWhisper.Integration.Tests;

/// <summary>
///     A request the app gave up waiting for may still be finished and billed by the service, so
///     no feature sends it again. A server that answers 408 did not do the work.
/// </summary>
public sealed class TimedOutAiRequestTests
{
    private static readonly PromptAction s_action = new()
    {
        Id = "prompt", Name = "Prompt", SystemPrompt = "Rewrite the input.",
    };

    public static TheoryData<string, bool> Callers()
    {
        var callers = new TheoryData<string, bool>();
        foreach (var caller in new[]
        {
            "cleanup", "translation", "prompt action", "prompt palette", "streamed command", "one-shot command",
            "transform selection",
        })
        {
            callers.Add(caller, true);
            callers.Add(caller, false);
        }

        return callers;
    }

    [Theory]
    [MemberData(nameof(Callers))]
    [Trait("Category", "Integration")]
    public Task ClientTimeout_IsSentOnce(string caller, bool streams) =>
        // What HttpClient throws when its timeout expires.
        RunAsync(caller, streams, () => throw new TaskCanceledException("timeout", new TimeoutException()),
            requests => Assert.Equal(1, requests));

    [Theory]
    [MemberData(nameof(Callers))]
    [Trait("Category", "Integration")]
    public Task RequestTimeoutAnswerFromTheServer_IsStillRepeated(string caller, bool streams) =>
        RunAsync(caller, streams, () => new HttpResponseMessage(HttpStatusCode.RequestTimeout),
            requests => Assert.True(requests >= 3, $"{requests} requests"));

    private static Task RunAsync(
        string caller, bool streams, Func<HttpResponseMessage> respond, Action<int> assertRequests) =>
        BoundedTest.RunAsync(async () =>
        {
            // Spoken commands stream onto the page in "codex" and are inserted in one go elsewhere.
            var app = caller == "one-shot command" ? "unknown-app" : "codex";
            await using var fixture = new OrchestratorCompositionFixture(
                focusedApp: (app, app), focusedWindowId: "integration-window");
            using var provider = new ChatProvider { Respond = respond, Streams = streams };
            SetField(fixture.PluginManager, "_llmProviders", new List<ILlmProviderRole> { provider });

            switch (caller)
            {
                case "cleanup":
                    fixture.Settings.Update(current => current with { CleanupLevel = CleanupLevel.Medium });
                    Assert.Equal("ready", (await DictateAsync(fixture)).Status);
                    Assert.Equal("Um hello there", Assert.Single(fixture.InsertionPlatform.Typed).Trim());
                    break;
                case "translation":
                    fixture.Settings.Update(current => current with
                    {
                        Language = "en", TranslationTargetLanguage = "de",
                    });
                    AssertFailed(fixture, await DictateAsync(fixture));
                    break;
                case "prompt action":
                    fixture.Provider.GetRequiredService<IPromptActionService>().AddAction(s_action);
                    fixture.Provider.GetRequiredService<IProfileService>().AddProfile(new Profile
                    {
                        Id = "profile", Name = "Profile", PromptActionId = s_action.Id,
                    });
                    AssertFailed(fixture, await DictateAsync(fixture, "profile"));
                    break;
                case "prompt palette":
                    await Assert.ThrowsAsync<PluginRequestException>(() =>
                        fixture.Provider.GetRequiredService<PromptPaletteService>()
                            .RunActionAsync(s_action, "hello", null, null, CancellationToken.None));
                    break;
                case "streamed command" or "one-shot command":
                    fixture.Settings.Update(current => current with { CommandModeEnabled = true });
                    AssertFailed(fixture, await DictateAsync(
                        fixture, spoken: "TypeWhisper write a haiku about the sea"));
                    break;
                case "transform selection":
                    await TransformSelectionAsync(fixture);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(caller), caller, null);
            }

            assertRequests(provider.Requests);
        });

    private static void AssertFailed(OrchestratorCompositionFixture fixture, DictationSessionResult result)
    {
        Assert.Equal("failed", result.Status);
        Assert.Empty(fixture.InsertionPlatform.Typed);
    }

    private static async Task TransformSelectionAsync(OrchestratorCompositionFixture fixture)
    {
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
        fixture.Plugin.EnqueueText("make it concise");
        fixture.FeedNonSilentAudio();
        await BoundedTest.WaitAsync(transform.ToggleAsync());

        Assert.Equal(0, platform.Insertions);
        Assert.StartsWith("Transform selection failed", warning);
    }

    private static async Task<DictationSessionResult> DictateAsync(
        OrchestratorCompositionFixture fixture, string? profileId = null, string spoken = "um hello there")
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
