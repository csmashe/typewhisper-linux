using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.PluginSDK.Models;
using Xunit;

namespace TypeWhisper.Integration.Tests;

/// <summary>How long the prompt palette waits for a streamed answer, and when it asks again.</summary>
public sealed class PromptPaletteStreamingTests
{
    private static readonly TimeSpan s_deadline = TimeSpan.FromSeconds(1);

    private static readonly PromptAction s_action = new()
    {
        Id = "palette-action",
        Name = "Rewrite",
        SystemPrompt = "Rewrite the text.",
        ProviderOverride = $"plugin:{StreamingProvider.Id}:{StreamingProvider.ModelId}",
    };

    [Fact]
    [Trait("Category", "Integration")]
    public Task AnswerThatKeepsArriving_IsNotCutOffAtTheDeadline() => RunAsync(async (palette, provider) =>
    {
        provider.Stream = Drip;

        Assert.Equal(string.Concat(Enumerable.Repeat("word ", 15)), await AskAsync(palette));
        Assert.Equal((1, 0), provider.Calls);
        return;

        static async IAsyncEnumerable<string> Drip([EnumeratorCancellation] CancellationToken ct)
        {
            for (var i = 0; i < 15; i++)
            {
                await Task.Delay(s_deadline / 10, ct);
                yield return "word ";
            }
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public Task Silence_EndsAtTheDeadlineAndIsNotSentAgain(bool afterText) => RunAsync(async (palette, provider) =>
    {
        provider.Stream = ct => provider.GoSilent(afterText, ct);

        await Assert.ThrowsAsync<TimeoutException>(() => AskAsync(palette));
        Assert.Equal((1, 0), provider.Calls);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task StreamThatEndsNormallyAtTheDeadline_IsNotACompleteAnswer() => RunAsync(async (palette, provider) =>
    {
        provider.Stream = EndWhenCanceled;

        await Assert.ThrowsAsync<TimeoutException>(() => AskAsync(palette));
        Assert.Equal((1, 0), provider.Calls);
        return;

        static async IAsyncEnumerable<string> EndWhenCanceled([EnumeratorCancellation] CancellationToken ct)
        {
            yield return "partial";
            await Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => { }, TaskScheduler.Default);
        }
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task ConnectionBrokenAfterText_IsNotSentAgain() => RunAsync(async (palette, provider) =>
    {
        provider.Stream = _ => Failing(Disconnected(), "partial");

        await Assert.ThrowsAsync<PluginRequestException>(() => AskAsync(palette));
        Assert.Equal((1, 0), provider.Calls);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task ConnectionBrokenBeforeText_AllowsAsManyRequestsAsDictation() => RunAsync(async (palette, provider) =>
    {
        provider.Stream = _ => Failing(Disconnected());
        provider.Batch = _ => throw Disconnected();

        await Assert.ThrowsAsync<PluginRequestException>(() => AskAsync(palette));
        Assert.Equal((3, 1), provider.Calls);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task DeadlineInTheFallbackRequest_IsNotSentAgain() => RunAsync(async (palette, provider) =>
    {
        provider.Stream = _ => Failing(Rejected());
        provider.Batch = provider.NeverAnswerAsync;

        await Assert.ThrowsAsync<TimeoutException>(() => AskAsync(palette));
        Assert.Equal((1, 1), provider.Calls);
    });

    [Theory]
    [InlineData("before text", 0)]
    [InlineData("after text", 0)]
    [InlineData("fallback request", 1)]
    [Trait("Category", "Integration")]
    public Task UserCancel_StopsWithoutAnotherRequest(string when, int batchCalls) => RunAsync(async (palette, provider) =>
    {
        palette.RequestDeadline = Timeout.InfiniteTimeSpan;
        provider.Stream = ct => when == "fallback request" ? Failing(Rejected()) : provider.GoSilent(when == "after text", ct);
        provider.Batch = provider.NeverAnswerAsync;
        using var user = new CancellationTokenSource();

        var run = palette.RunActionAsync(s_action, "hello", null, null, user.Token);
        await BoundedTest.WaitAsync(provider.Waiting.Task);
        await user.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal((1, batchCalls), provider.Calls);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task DefaultDeadline_LeavesTheProvidersOwnLimitsInCharge() => RunAsync((palette, _) =>
    {
        Assert.True(palette.RequestDeadline > SseSilenceLimits.s_default.BeforeFirstText);
        return Task.CompletedTask;
    }, shortDeadline: false);

    private static Task<string> AskAsync(PromptPaletteService palette) =>
        palette.RunActionAsync(s_action, "hello", null, null, CancellationToken.None);

    private static async IAsyncEnumerable<string> Failing(PluginRequestException failure, params string[] texts)
    {
        await Task.Yield();
        foreach (var text in texts)
            yield return text;
        throw failure;
    }

    private static PluginRequestException Disconnected() => new("Connection lost", PluginRequestFailureKind.Network);

    // As from a gateway that does not support streaming.
    private static PluginRequestException Rejected() =>
        new("API error 400", PluginRequestFailureKind.InvalidRequest, 400);

    private static Task RunAsync(Func<PromptPaletteService, StreamingProvider, Task> body, bool shortDeadline = true) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture();
            var provider = new StreamingProvider();
            typeof(PluginManager)
                .GetField("_llmProviders", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(fixture.PluginManager, new List<ILlmProviderRole> { provider });
            var palette = fixture.Provider.GetRequiredService<PromptPaletteService>();
            if (shortDeadline)
                palette.RequestDeadline = s_deadline;
            await body(palette, provider);
        });

    private sealed class StreamingProvider : ILlmProviderRole
    {
        internal const string Id = "integration.streaming-llm";
        internal const string ModelId = "streaming-model";
        private int _batchCalls;
        private int _streamCalls;

        public string PluginId => Id;
        public string ProviderName => "Streaming integration LLM";
        public bool IsAvailable => true;
        public IReadOnlyList<PluginModelInfo> SupportedModels { get; } = [new(ModelId, "Streaming model")];

        internal Func<CancellationToken, IAsyncEnumerable<string>> Stream { get; set; } = null!;
        internal Func<CancellationToken, Task<string>> Batch { get; set; } = _ => Task.FromResult("batch");
        internal (int Stream, int Batch) Calls => (_streamCalls, _batchCalls);
        internal TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal async Task<string> NeverAnswerAsync(CancellationToken ct)
        {
            Waiting.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return "";
        }

        internal async IAsyncEnumerable<string> GoSilent(
            bool afterText, [EnumeratorCancellation] CancellationToken ct)
        {
            if (afterText)
                yield return "partial";
            await NeverAnswerAsync(ct);
        }

        public Task<string> ProcessAsync(string systemPrompt, string userText, string model, CancellationToken ct)
        {
            _batchCalls++;
            return Batch(ct);
        }

        public IAsyncEnumerable<string> ProcessStreamingAsync(
            string systemPrompt, string userText, string model, CancellationToken ct)
        {
            _streamCalls++;
            return Stream(ct);
        }
    }
}
