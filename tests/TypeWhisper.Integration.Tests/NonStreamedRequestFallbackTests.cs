using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using Xunit;

namespace TypeWhisper.Integration.Tests;

/// <summary>
///     The streaming-to-batch fallback repeats a request without streaming. When the provider did
///     not stream the first one, that would send the identical request again.
/// </summary>
public sealed class NonStreamedRequestFallbackTests
{
    private const string Command = "TypeWhisper write a haiku about the sea";
    private const string ProfileId = "fallback-profile";

    private static readonly PromptAction s_action = new()
    {
        Id = "fallback-action",
        Name = "Rewrite",
        SystemPrompt = "Rewrite the text.",
        ProviderOverride = $"plugin:{FailingProvider.Id}:{FailingProvider.ModelId}",
    };

    [Theory]
    [InlineData("timeout")]
    [InlineData("400")]
    [InlineData("404")]
    [InlineData("empty")]
    [Trait("Category", "Integration")]
    public Task PromptAction_FailedRequestThatWasNotStreamed_IsSentOnce(string kind)
    {
        return RunWithFixtureAsync(async (fixture, provider) =>
        {
            provider.Streams = false;
            provider.Failure = CreateFailure(kind);

            var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => RunPromptActionAsync(fixture));

            Assert.Equal(provider.Failure!.Message, error.Message);
            Assert.Equal(1, provider.BatchCalls);
        });
    }

    [Fact]
    [Trait("Category", "Integration")]
    public Task PromptAction_FailedStreamBeforeAnyText_IsRetriedOnceWithoutStreaming()
    {
        return RunWithFixtureAsync(async (fixture, provider) =>
        {
            provider.Failure = CreateFailure("400");

            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => RunPromptActionAsync(fixture));

            Assert.Equal(1, provider.StreamCalls);
            Assert.Equal(1, provider.BatchCalls);
        });
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("400")]
    [InlineData("404")]
    [InlineData("empty")]
    [InlineData("no text")]
    [Trait("Category", "Integration")]
    public Task SpokenCommand_FailedRequestThatWasNotStreamed_IsSentOnce(string kind)
    {
        return RunWithFixtureAsync(async (fixture, provider) =>
        {
            provider.Streams = false;
            provider.Failure = CreateFailure(kind);

            var result = await RunSpokenCommandAsync(fixture);

            Assert.Equal("failed", result.Status);
            Assert.Empty(fixture.InsertionPlatform.Typed);
            Assert.Equal(1, provider.BatchCalls);
        });
    }

    [Fact]
    [Trait("Category", "Integration")]
    public Task SpokenCommand_FailedStreamBeforeAnyText_IsRetriedOnceWithoutStreaming()
    {
        return RunWithFixtureAsync(async (fixture, provider) =>
        {
            provider.Failure = CreateFailure("400");

            var result = await RunSpokenCommandAsync(fixture);

            Assert.Equal("failed", result.Status);
            Assert.Equal(1, provider.StreamCalls);
            Assert.Equal(1, provider.BatchCalls);
        });
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("400")]
    [InlineData("404")]
    [InlineData("empty")]
    [Trait("Category", "Integration")]
    public Task PromptPalette_FailedRequestThatWasNotStreamed_IsSentOnce(string kind)
    {
        return RunWithFixtureAsync(async (fixture, provider) =>
        {
            provider.Streams = false;
            provider.Failure = CreateFailure(kind);
            var palette = fixture.Provider.GetRequiredService<PromptPaletteService>();

            var error = await Assert.ThrowsAnyAsync<Exception>(() =>
                palette.RunActionAsync(s_action, "hello", null, null, CancellationToken.None));

            Assert.Same(provider.Failure, error);
            Assert.Equal(1, provider.BatchCalls);
        });
    }

    [Fact]
    [Trait("Category", "Integration")]
    public Task PromptPalette_DeadlineOnRequestThatWasNotStreamed_DoesNotSendItAgain()
    {
        return RunWithFixtureAsync(async (fixture, provider) =>
        {
            provider.Streams = false;
            provider.NeverAnswers = true;
            var palette = fixture.Provider.GetRequiredService<PromptPaletteService>();
            palette.RequestDeadline = TimeSpan.FromMilliseconds(200);

            await Assert.ThrowsAnyAsync<TimeoutException>(() =>
                palette.RunActionAsync(s_action, "hello", null, null, CancellationToken.None));

            Assert.Equal(1, provider.BatchCalls);
        });
    }

    [Fact]
    [Trait("Category", "Integration")]
    public Task PromptPalette_FailedStreamBeforeAnyText_IsRetriedOnceWithoutStreaming()
    {
        return RunWithFixtureAsync(async (fixture, provider) =>
        {
            provider.Failure = CreateFailure("400");
            var palette = fixture.Provider.GetRequiredService<PromptPaletteService>();

            await Assert.ThrowsAsync<PluginRequestException>(() =>
                palette.RunActionAsync(s_action, "hello", null, null, CancellationToken.None));

            Assert.Equal(1, provider.StreamCalls);
            Assert.Equal(1, provider.BatchCalls);
        });
    }

    // OpenAI Compatible reports its own limit as a TimeoutException.
    [Theory]
    [InlineData("prompt action")]
    [InlineData("spoken command")]
    [InlineData("prompt palette")]
    [Trait("Category", "Integration")]
    public Task TimedOutStreamBeforeAnyText_IsNotSentAgain(string caller)
    {
        return RunWithFixtureAsync(async (fixture, provider) =>
        {
            provider.Failure = CreateFailure("timeout");

            switch (caller)
            {
                case "prompt action":
                    await Assert.ThrowsAnyAsync<InvalidOperationException>(() => RunPromptActionAsync(fixture));
                    break;
                case "spoken command":
                    Assert.Equal("failed", (await RunSpokenCommandAsync(fixture)).Status);
                    break;
                default:
                    await Assert.ThrowsAsync<TimeoutException>(() =>
                        fixture.Provider.GetRequiredService<PromptPaletteService>()
                            .RunActionAsync(s_action, "hello", null, null, CancellationToken.None));
                    break;
            }

            Assert.Equal(1, provider.StreamCalls);
            Assert.Equal(0, provider.BatchCalls);
        });
    }

    [Fact]
    [Trait("Category", "Integration")]
    public Task PromptActionAndPalette_RequestThatWasNotStreamedAndYieldedNothing_IsSentOnce()
    {
        return RunWithFixtureAsync(async (fixture, provider) =>
        {
            provider.Streams = false;
            provider.YieldsNothing = true;
            var palette = fixture.Provider.GetRequiredService<PromptPaletteService>();

            await RunPromptActionAsync(fixture);
            Assert.Equal(1, provider.BatchCalls);

            Assert.Empty(await palette.RunActionAsync(s_action, "hello", null, null, CancellationToken.None));
            Assert.Equal(2, provider.BatchCalls);
        });
    }

    private static Exception? CreateFailure(string kind)
    {
        return kind switch
        {
            "timeout" => new TimeoutException("The server did not answer in time."),
            "400" => new PluginRequestException("API error 400", PluginRequestFailureKind.InvalidRequest, 400),
            "404" => new PluginRequestException("API error 404", PluginRequestFailureKind.InvalidRequest, 404),
            "empty" => new PluginRequestException("No answer.", PluginRequestFailureKind.EmptyResponse),
            _ => null,
        };
    }

    private static Task RunWithFixtureAsync(Func<OrchestratorCompositionFixture, FailingProvider, Task> body)
    {
        return BoundedTest.RunAsync(async () =>
        {
            // "codex" is an app a spoken command streams straight onto the page for.
            await using var fixture = new OrchestratorCompositionFixture(
                focusedApp: ("codex", "codex — integration")
            );
            fixture.Settings.Save(fixture.Settings.Current with { CommandModeEnabled = true });
            var provider = new FailingProvider();
            typeof(PluginManager)
                .GetField("_llmProviders", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(fixture.PluginManager, new List<ILlmProviderRole> { provider });
            await body(fixture, provider);
        });
    }

    private static Task<TextProcessingResult> RunPromptActionAsync(OrchestratorCompositionFixture fixture)
    {
        fixture.Provider.GetRequiredService<IPromptActionService>().AddAction(s_action);
        fixture.Provider.GetRequiredService<IProfileService>().AddProfile(
            new Profile { Id = ProfileId, Name = "Fallback", PromptActionId = s_action.Id }
        );
        return BoundedTest.WaitAsync(fixture.Orchestrator.ProcessTextAsync(
            new TextProcessingRequest("hello", null, null, null, ProfileId),
            CancellationToken.None
        ));
    }

    private static async Task<DictationSessionResult> RunSpokenCommandAsync(OrchestratorCompositionFixture fixture)
    {
        fixture.Plugin.EnqueueText(Command);
        var sessionId = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync());
        fixture.FeedNonSilentAudio();
        var resultTask = fixture.WaitForResultAsync(sessionId);
        await BoundedTest.WaitAsync(fixture.Orchestrator.StopAsync());
        return await BoundedTest.WaitAsync(resultTask);
    }

    // Fails every request, or answers it without text when Failure is null.
    private sealed class FailingProvider : ILlmProviderRole
    {
        internal const string Id = "integration.failing-llm";
        internal const string ModelId = "failing-model";

        public string PluginId => Id;
        public string ProviderName => "Failing integration LLM";
        public bool IsAvailable => true;
        public IReadOnlyList<PluginModelInfo> SupportedModels { get; } = [new(ModelId, "Failing model")];

        internal bool Streams { get; set; } = true;
        internal bool NeverAnswers { get; set; }
        internal bool YieldsNothing { get; set; }
        internal Exception? Failure { get; set; }
        internal int StreamCalls { get; private set; }
        internal int BatchCalls { get; private set; }

        public bool StreamsResponse(string model) => Streams;

        public async Task<string> ProcessAsync(
            string systemPrompt, string userText, string model, CancellationToken ct)
        {
            BatchCalls++;
            if (NeverAnswers)
                await Task.Delay(Timeout.Infinite, ct);
            return Failure is null ? string.Empty : throw Failure;
        }

        public async IAsyncEnumerable<string> ProcessStreamingAsync(
            string systemPrompt, string userText, string model, [EnumeratorCancellation] CancellationToken ct)
        {
            if (!Streams)
            {
                var answer = await ProcessAsync(systemPrompt, userText, model, ct);
                if (!YieldsNothing)
                    yield return answer;
                yield break;
            }

            StreamCalls++;
            if (Failure is not null)
                throw Failure;
        }
    }
}
