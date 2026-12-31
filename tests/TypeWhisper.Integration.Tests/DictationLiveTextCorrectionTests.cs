using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Integration.Tests.TestDoubles;
using TypeWhisper.Linux.Services;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using Xunit;

namespace TypeWhisper.Integration.Tests;

public sealed class DictationLiveTextCorrectionTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public Task EmptyFinalText_InsertsAndSavesTheCorrectedLiveText() =>
        BoundedTest.RunAsync(async () =>
        {
            const string mistaken = "Wir gehen im Waldaz.";
            const string corrected = "Wir gehen im Wald spazieren.";
            await using var fixture = new OrchestratorCompositionFixture();
            var session = new ScriptedStreamingSession("");
            fixture.Plugin.SupportsStreaming = true;
            fixture.Plugin.StreamingSession = session;
            fixture.Plugin.EnqueueText("");
            fixture.Settings.Update(current => current with
            {
                LiveTranscriptionEnabled = true,
                LiveTranscriptionStreamingEnabled = true,
            });
            // A recording only streams on an engine that is already active.
            await fixture.Provider.GetRequiredService<ModelManagerService>()
                .LoadModelAsync(fixture.Settings.Current.SelectedModelId!);

            var correctedPreview = new TaskCompletionSource<string>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            using var subscription = fixture.EventBus.Subscribe<PartialTranscriptionUpdateEvent>(update =>
            {
                if (update.PartialText != mistaken)
                {
                    correctedPreview.TrySetResult(update.PartialText);
                }

                return Task.CompletedTask;
            });

            var sessionId = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync());
            fixture.FeedNonSilentAudio();
            await BoundedTest.WaitAsync(session.FirstAudio.Task);
            RaiseInterim(session, mistaken);
            RaiseInterim(session, corrected);
            Assert.Equal(corrected, await BoundedTest.WaitAsync(correctedPreview.Task));

            var resultTask = fixture.WaitForResultAsync(sessionId);
            await BoundedTest.WaitAsync(fixture.Orchestrator.StopAsync());
            var result = await BoundedTest.WaitAsync(resultTask);

            Assert.Equal("ready", result.Status);
            Assert.Equal(corrected, result.Text);
            Assert.Equal(1, fixture.Plugin.TranscriptionCount);
            Assert.Equal(corrected, Assert.Single(fixture.InsertionPlatform.Typed).Trim());
            var record = Assert.Single(fixture.History.Records);
            Assert.Equal(corrected, record.RawText);
            Assert.Equal(corrected, record.FinalText);
        });

    // The scripted session only sends final segments on its own.
    private static void RaiseInterim(ScriptedStreamingSession session, string text)
    {
        var field = typeof(ScriptedStreamingSession).GetField(
            nameof(ScriptedStreamingSession.TranscriptReceived),
            BindingFlags.Instance | BindingFlags.NonPublic
        );
        var handler = Assert.IsType<Action<StreamingTranscriptEvent>>(field?.GetValue(session));
        handler(new StreamingTranscriptEvent(text, false));
    }
}
