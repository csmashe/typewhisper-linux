using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using Xunit;

namespace TypeWhisper.Integration.Tests;

public sealed class DictationHistoryProcessingDetailsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task PromptAction_RecordsLlmAndTimings_AndKeepsPromptsOnlyWithProvenance(bool captureProvenance) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture();
            fixture.Settings.Save(fixture.Settings.Current with { CaptureLlmProvenance = captureProvenance });
            AddPromptProfile(fixture);
            fixture.Llm.EnqueueStream("Rewritten ", "text");
            fixture.Plugin.EnqueueText("spoken text");

            await DictateAsync(fixture, "profile");

            var record = Assert.Single(fixture.History.Records);
            Assert.Equal(TranscriptionRecordStatus.Succeeded, record.Status);
            Assert.True(record.TranscriptionSeconds >= 0);
            Assert.Equal(fixture.Llm.ProviderName, record.LlmProvider);
            Assert.Equal("scripted-llm-model", record.LlmModel);
            Assert.True(record.LlmSeconds >= 0);
            Assert.Equal(captureProvenance ? 1 : 0, record.LlmCalls.Count);
        });

    [Fact]
    public Task PlainDictation_RecordsTranscriptionTimeButNoLlm() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        fixture.Plugin.EnqueueText("spoken text");

        await DictateAsync(fixture);

        var record = Assert.Single(fixture.History.Records);
        Assert.True(record.TranscriptionSeconds >= 0);
        Assert.Null(record.LlmProvider);
        Assert.Null(record.LlmModel);
        Assert.Null(record.LlmSeconds);
    });

    [Fact]
    public Task TranscriptionTime_CountsWaitsBetweenTheRecordingEndAndTheDecode() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        fixture.Orchestrator.RecordingCaptured += (_, _) => Thread.Sleep(300);
        fixture.Plugin.EnqueueText("spoken text");

        await DictateAsync(fixture);

        var record = Assert.Single(fixture.History.Records);
        Assert.True(record.TranscriptionSeconds >= 0.3, $"Recorded {record.TranscriptionSeconds} s.");
    });

    [Fact]
    public Task FailedPromptAction_NamesTheLlmButRecordsNoLlmTime() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        AddPromptProfile(fixture);
        fixture.Llm.Failure = new InvalidOperationException("processing failed");
        fixture.Plugin.EnqueueText("spoken text");

        await DictateAsync(fixture, "profile");

        var record = Assert.Single(fixture.History.Records);
        Assert.Equal(fixture.Llm.ProviderName, record.LlmProvider);
        Assert.Null(record.LlmSeconds);
    });

    private static string HistoryPath => Path.Join(TypeWhisperEnvironment.DataPath, "history.json");

    [Theory]
    [InlineData(PluginRequestFailureKind.ServerError, 500)]
    [InlineData(PluginRequestFailureKind.Network, null)]
    public Task FailedPromptAction_ReloadsSentPromptsWithoutAReply(PluginRequestFailureKind kind, int? status) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture();
            fixture.Settings.Update(current => current with { CaptureLlmProvenance = true });
            AddPromptProfile(fixture);
            fixture.Llm.Failure = new PluginRequestException("request failed", kind, status, retryAfter: TimeSpan.Zero);
            fixture.Plugin.EnqueueText("spoken text");

            await DictateAsync(fixture, "profile");

            var failed = Assert.Single(new HistoryService(HistoryPath).Records);
            Assert.Equal(TranscriptionRecordStatus.ProcessingFailed, failed.Status);
            Assert.Equal(failed.RawText, failed.FinalText);
            Assert.Equal(3, fixture.Llm.StreamCalls);
            Assert.Equal(1, fixture.Llm.BatchCalls);
            var sent = Assert.Single(fixture.Llm.Prompts.Distinct());
            Assert.Equal(2, failed.LlmCalls.Count); // one stream and one batch fallback, regardless of transport retries
            Assert.All(failed.LlmCalls, call =>
            {
                Assert.Equal("PromptAction", call.Stage);
                Assert.Equal(sent, (call.SystemPromptSent, call.UserPromptSent));
                Assert.True(string.IsNullOrEmpty(call.ResponseReceived));
                Assert.Null(call.DurationSeconds);
            });
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task InterruptedPromptAction_RespectsCaptureAndNeverUsesAPartialReplyAsFinalText(bool capture) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture();
            fixture.Settings.Update(current => current with { CaptureLlmProvenance = capture });
            AddPromptProfile(fixture);
            fixture.Plugin.EnqueueText("spoken text");
            fixture.Llm.EnqueueStream("partial ", "reply");
            fixture.Llm.FailureAfterDeltas = new PluginRequestException("connection dropped", PluginRequestFailureKind.Network);

            await DictateAsync(fixture, "profile");

            var failed = Assert.Single(new HistoryService(HistoryPath).Records);
            Assert.Equal(TranscriptionRecordStatus.ProcessingFailed, failed.Status);
            Assert.Equal("spoken text", failed.FinalText);
            var sent = Assert.Single(fixture.Llm.Prompts);
            if (capture)
            {
                var call = Assert.Single(failed.LlmCalls);
                Assert.Equal(sent, (call.SystemPromptSent, call.UserPromptSent));
                Assert.Equal("partial reply", call.ResponseReceived);
                Assert.Null(call.DurationSeconds);
            }
            else
            {
                Assert.Empty(failed.LlmCalls);
                var json = await File.ReadAllTextAsync(HistoryPath);
                Assert.DoesNotContain(sent.System, json);
                Assert.DoesNotContain("partial reply", json);
            }
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task FailedRetry_AddsOnlyOptedInCallsUntilASuccessfulRetry(bool firstCapture, bool retryCapture) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture();
            fixture.Settings.Update(current => current with { CaptureLlmProvenance = firstCapture });
            AddPromptProfile(fixture);
            fixture.Llm.Failure = new PluginRequestException("denied", PluginRequestFailureKind.Authentication);
            fixture.Plugin.EnqueueText("first input");
            await DictateAsync(fixture, "profile");
            var failed = Assert.Single(fixture.History.Records);

            fixture.Settings.Update(current => current with { CaptureLlmProvenance = retryCapture });
            var actions = fixture.Provider.GetRequiredService<IPromptActionService>();
            var action = actions.Actions.Single(a => a.Id == "prompt");
            actions.UpdateAction(action with { SystemPrompt = "New attempt only." });
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Plugin.EnqueueResult(async ct =>
            {
                entered.SetResult();
                await release.Task.WaitAsync(ct);
                return new PluginTranscriptionResult("retry input", "en", 1);
            });
            var retry = fixture.Orchestrator.RetryFromHistoryAsync(failed.Id);
            try
            {
                await BoundedTest.WaitAsync(entered.Task);
                Assert.Equal(failed, Assert.Single(fixture.History.Records));
            }
            finally
            {
                release.TrySetResult();
            }
            await Assert.ThrowsAsync<InvalidOperationException>(() => retry);

            var retried = Assert.Single(new HistoryService(HistoryPath).Records);
            Assert.Equal(failed.FinalText, retried.FinalText);
            Assert.Equal("retry input", retried.RawText);
            var expected = fixture.Llm.Prompts.Where((_, index) => index == 0 ? firstCapture : retryCapture);
            Assert.Equal(2, fixture.Llm.Prompts.Count);
            Assert.Equal(expected, retried.LlmCalls.Select(call => (call.SystemPromptSent, call.UserPromptSent)));
            if (!retryCapture)
                Assert.DoesNotContain("New attempt only.", await File.ReadAllTextAsync(HistoryPath));

            fixture.Llm.Failure = null;
            fixture.Plugin.EnqueueText("third input");
            fixture.Llm.EnqueueStream("final text");
            var success = await fixture.Orchestrator.RetryFromHistoryAsync(failed.Id);
            Assert.Equal(TranscriptionRecordStatus.Succeeded, success.Status);
            if (retryCapture)
                Assert.Equal("final text", Assert.Single(success.LlmCalls).ResponseReceived);
            else
                Assert.Empty(success.LlmCalls);
        });

    [Fact]
    public Task Retry_RecordsFreshTimings() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        fixture.Plugin.EnqueueFailure("provider unavailable");
        await DictateAsync(fixture);
        var failed = Assert.Single(fixture.History.Records);
        Assert.Null(failed.TranscriptionSeconds);

        fixture.Plugin.EnqueueText("recovered");
        var recovered = await fixture.Orchestrator.RetryFromHistoryAsync(failed.Id);

        Assert.True(recovered.TranscriptionSeconds >= 0);
        Assert.Null(recovered.LlmProvider);
    });

    [Fact]
    public Task RetryWhosePromptFails_RecordsTheRetrysTimings() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        fixture.Settings.Save(fixture.Settings.Current with { CaptureLlmProvenance = true });
        AddPromptProfile(fixture);
        fixture.Plugin.EnqueueFailure("provider unavailable");
        await DictateAsync(fixture, "profile");
        var failed = Assert.Single(fixture.History.Records);
        Assert.Null(failed.TranscriptionSeconds);

        fixture.Llm.Failure = new InvalidOperationException("processing failed");
        fixture.Plugin.EnqueueText("new raw text");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Orchestrator.RetryFromHistoryAsync(failed.Id));

        var retried = Assert.Single(fixture.History.Records);
        Assert.Equal(TranscriptionRecordStatus.ProcessingFailed, retried.Status);
        Assert.Equal("new raw text", retried.RawText);
        Assert.True(retried.TranscriptionSeconds >= 0);
        Assert.Equal(fixture.Llm.ProviderName, retried.LlmProvider);
        Assert.Null(retried.LlmSeconds);
        Assert.NotEmpty(retried.LlmCalls);
    });

    [Fact]
    public Task RetryWhosePromptFails_KeepsTheLlmDetailsOfTheKeptFinalText() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        fixture.Settings.Save(fixture.Settings.Current with { CaptureLlmProvenance = true });
        AddPromptProfile(fixture);
        fixture.Llm.EnqueueStream("Rewritten ", "text");
        fixture.Plugin.EnqueueText("spoken text");
        await DictateAsync(fixture, "profile");
        var original = Assert.Single(fixture.History.Records);
        var originalCall = Assert.Single(original.LlmCalls);
        Assert.NotNull(original.LlmSeconds);

        fixture.Llm.Failure = new InvalidOperationException("processing failed");
        fixture.Plugin.EnqueueText("new raw text");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Orchestrator.RetryFromHistoryAsync(original.Id));

        var retried = Assert.Single(fixture.History.Records);
        Assert.Equal("new raw text", retried.RawText);
        Assert.Equal(original.FinalText, retried.FinalText);
        Assert.Equal(original.LlmSeconds, retried.LlmSeconds);
        Assert.Equal(originalCall, retried.LlmCalls[0]);
        Assert.Equal(fixture.Llm.Prompts.Last().User, retried.LlmCalls[^1].UserPromptSent);
    });

    private static void AddPromptProfile(OrchestratorCompositionFixture fixture)
    {
        fixture.Provider.GetRequiredService<IPromptActionService>().AddAction(new PromptAction
        {
            Id = "prompt", Name = "Prompt", SystemPrompt = "Rewrite the input.",
            ProviderOverride = "plugin:integration.scripted-llm:scripted-llm-model",
        });
        fixture.Provider.GetRequiredService<IProfileService>().AddProfile(new Profile
        {
            Id = "profile", Name = "Profile", PromptActionId = "prompt",
        });
    }

    private static async Task DictateAsync(OrchestratorCompositionFixture fixture, string? profileId = null)
    {
        Assert.True(await fixture.Orchestrator.StartAsync(profileId) > 0);
        fixture.FeedNonSilentAudio();
        await fixture.Orchestrator.StopAsync();
    }
}
