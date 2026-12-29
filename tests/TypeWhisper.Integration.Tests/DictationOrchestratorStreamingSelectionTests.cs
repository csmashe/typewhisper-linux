using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Integration.Tests.TestDoubles;
using TypeWhisper.Linux.Services;
using Xunit;

namespace TypeWhisper.Integration.Tests;

public sealed class DictationOrchestratorStreamingSelectionTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public Task Start_StreamsWithTheDictationsModel_WhenPluginSettingsChangedTheEngineSelection() =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture();
            var session = new ScriptedStreamingSession("Streamed text.");
            fixture.Plugin.SupportsStreaming = true;
            fixture.Plugin.StreamingSession = session;
            fixture.Settings.Update(current => current with
            {
                LiveTranscriptionEnabled = true,
                LiveTranscriptionStreamingEnabled = true,
            });
            await fixture.Provider.GetRequiredService<ModelManagerService>()
                .LoadModelAsync(fixture.Settings.Current.SelectedModelId!);

            // A plugin settings save selects another model behind the active one.
            fixture.Plugin.SelectModel("other-model");

            var sessionId = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync());
            fixture.FeedNonSilentAudio();
            await BoundedTest.WaitAsync(session.FirstAudio.Task);
            var resultTask = fixture.WaitForResultAsync(sessionId);
            await BoundedTest.WaitAsync(fixture.Orchestrator.StopAsync());

            Assert.Equal("Streamed text.", (await BoundedTest.WaitAsync(resultTask)).Text);
            Assert.Equal([RecordingTranscriptionPlugin.ModelId], fixture.Plugin.StreamedModels);
        });
}
