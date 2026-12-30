using System.Collections.Concurrent;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using Xunit;

namespace TypeWhisper.Integration.Tests;

[Trait("Category", "Integration")]
public sealed class DictationOrchestratorLongTypingTests
{
    [Theory]
    [InlineData("chrome", TextInsertionStrategy.Auto, TextInsertionStatus.Pasted)]
    [InlineData("gnome-terminal", TextInsertionStrategy.Auto, TextInsertionStatus.Pasted)]
    [InlineData("editor", TextInsertionStrategy.DirectTyping, TextInsertionStatus.CopiedToClipboard)]
    public Task LongDictation_IsDeliveredOnceAndHistoryReportsTheActualOutcome(
        string app, TextInsertionStrategy strategy, TextInsertionStatus expected)
    {
        return BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture(focusedApp: (app, "integration"));
            var platform = fixture.InsertionPlatform;
            platform.MaxDirectTypingLength = 2048;
            platform.CanTypeNonAscii = false;
            fixture.Settings.Update(current => current with
            {
                AppInsertionStrategies = new Dictionary<string, TextInsertionStrategy> { [app] = strategy },
            });
            var text = string.Join(' ', Enumerable.Range(1, 1800).Select(i => $"sample{i}"));
            fixture.Plugin.EnqueueText(strategy == TextInsertionStrategy.DirectTyping ? text + " press enter" : text);
            var states = new ConcurrentQueue<DictationOverlayState>();
            fixture.Orchestrator.OverlayStateChanged += (_, state) => states.Enqueue(state);

            var id = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync());
            fixture.FeedNonSilentAudio();
            var result = fixture.WaitForResultAsync(id);
            await BoundedTest.WaitAsync(fixture.Orchestrator.StopAsync());

            Assert.Equal("ready", (await BoundedTest.WaitAsync(result)).Status);
            var record = Assert.Single(fixture.History.Records);
            Assert.Equal(expected, record.InsertionStatus);
            Assert.Equal(text, record.FinalText);
            Assert.Empty(platform.Typed);
            Assert.Equal([text + " "], platform.ClipboardWrites);
            Assert.Equal(expected == TextInsertionStatus.Pasted ? 1 : 0, platform.PasteAttemptCount);
            Assert.Equal(0, platform.EnterCount);
            if (expected == TextInsertionStatus.CopiedToClipboard)
                Assert.Contains(states, state => state is { ShowFeedback: true, FeedbackIsError: false }
                    && state.FeedbackText == Loc.Instance["TextInsertion.LongTypingClipboardFallback"]);
        });
    }
}
