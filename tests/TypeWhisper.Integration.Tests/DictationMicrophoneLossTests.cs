using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using Xunit;

namespace TypeWhisper.Integration.Tests;

public sealed class DictationMicrophoneLossTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public Task StoppedAudio_WarnsWhileItLastsAndStillInsertsTheCapturedText()
    {
        return BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture(
                microphoneCheckInterval: TimeSpan.FromMilliseconds(100)
            );
            fixture.Plugin.EnqueueText("text before the loss");
            var states = new List<DictationOverlayState>();
            fixture.Orchestrator.OverlayStateChanged += (_, state) =>
            {
                lock (states)
                {
                    states.Add(state);
                }
            };

            var sessionId = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync());
            fixture.FeedNonSilentAudio();

            await WaitForAsync(states, state => state.StatusText == Loc.Instance["Dictation.StatusMicrophoneLost"]);
            Assert.True(fixture.Orchestrator.IsRecording);

            fixture.FeedNonSilentAudio();
            await WaitForAsync(states, state => state.StatusText == Loc.Instance["Dictation.StatusRecording"]);

            await BoundedTest.WaitAsync(fixture.Orchestrator.StopAsync());
            var result = await fixture.WaitForResultAsync(sessionId);
            Assert.Equal("text before the loss", result.Text);
        });
    }

    private static async Task WaitForAsync(
        List<DictationOverlayState> states,
        Func<DictationOverlayState, bool> matches
    )
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            lock (states)
            {
                if (states.Count > 0 && matches(states[^1]))
                {
                    return;
                }
            }

            await Task.Delay(100);
        }

        lock (states)
        {
            Assert.Fail($"No such overlay state appeared; it still shows \"{states[^1].StatusText}\".");
        }
    }
}
