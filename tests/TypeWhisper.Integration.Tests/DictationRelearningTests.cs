using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.ActiveWindow;
using Xunit;

namespace TypeWhisper.Integration.Tests;

public sealed class DictationRelearningTests
{
    [Theory]
    [InlineData("Jonson", "Johnson", "Jonson")]
    [InlineData("sharepont", "sharepoint", "SharePoints")]
    [InlineData("Johnsons", "Johnson", "Johnsons")]
    [Trait("Category", "Integration")]
    public Task LaterEditChangesTheAppliedRule(string original, string learned, string corrected)
    {
        return BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture();
            var dictionary = fixture.Provider.GetRequiredService<IDictionaryService>();
            var tracker = fixture.Provider.GetRequiredService<TargetAppCorrectionLearningService>();
            var initial = Assert.Single(dictionary.LearnCorrections([new CorrectionSuggestion(original, learned)]));
            fixture.AtSpi.IsRunning = true;
            fixture.AtSpi.CurrentFocusedElement = new AtSpiElementRef("app", "/field");
            fixture.AtSpi.FieldText = $"Ask {learned} for the key ";
            fixture.Settings.Update(s => s with { TargetAppCorrectionLearningEnabled = true });
            fixture.Plugin.EnqueueText($"Ask {original} for the key");
            var session = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync());
            fixture.FeedNonSilentAudio();
            await BoundedTest.WaitAsync(fixture.Orchestrator.StopAsync());
            var result = await BoundedTest.WaitAsync(fixture.WaitForResultAsync(session));
            Assert.Equal(fixture.AtSpi.FieldText, result.Text + " ");

            Assert.True(SpinWait.SpinUntil(() => tracker.WatchedText is not null, TimeSpan.FromSeconds(5)));
            fixture.AtSpi.EditAndLeave($"Ask {corrected} for the key ");
            await BoundedTest.WaitAsync(tracker.LastCommitTask!);

            Assert.Equal(corrected, dictionary.PreviewCorrections(original));
            if (original == corrected)
                Assert.Empty(dictionary.Entries);
            else
                Assert.Equal(initial.Id, Assert.Single(dictionary.Entries).Id);
        });
    }
}
