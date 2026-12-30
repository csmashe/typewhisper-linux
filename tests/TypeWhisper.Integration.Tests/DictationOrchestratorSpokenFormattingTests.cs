using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services;
using Xunit;

namespace TypeWhisper.Integration.Tests;

public sealed class DictationOrchestratorSpokenFormattingTests
{
    [Theory]
    [InlineData(SpokenFormattingStrategy.FallbackOnly, "hello, world\nnext?")]
    [InlineData(SpokenFormattingStrategy.NativeOnly, "hello comma world new line next question mark")]
    [Trait("Category", "Integration")]
    public Task Dictation_AppliesResolvedStrategy(SpokenFormattingStrategy strategy, string expected)
    {
        return BoundedTest.RunAsync(async () =>
        {
            var pipeline = new RecordingPipeline();
            await using var fixture = new OrchestratorCompositionFixture(pipeline: pipeline);
            fixture.Settings.Update(current => current.WithLanguageHints(["en"]) with
            {
                SpokenFormattingStrategy = strategy,
            });
            fixture.Plugin.EnqueueText("hello comma world new line next question mark");
            var sessionId = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync());
            Assert.True(sessionId > 0);
            fixture.FeedNonSilentAudio();
            var resultTask = fixture.WaitForResultAsync(sessionId);
            await BoundedTest.WaitAsync(fixture.Orchestrator.StopAsync());
            var result = await BoundedTest.WaitAsync(resultTask);
            Assert.Equal("ready", result.Status);
            Assert.Equal(expected, result.Text);
            Assert.NotNull(pipeline.Result);
            var spokenSteps = pipeline.Result.Steps.Where(step => step.Name is
                PostProcessingStepNames.SpokenFormatting or PostProcessingStepNames.SpokenCommands or PostProcessingStepNames.SpokenPunctuation);
            Assert.Equal(strategy == SpokenFormattingStrategy.FallbackOnly ? ["SpokenFormatting"] : [],
                spokenSteps.Select(step => step.Name));
        });
    }

    [Theory]
    [InlineData(true, "hello comma world", "en", "hello, world")]
    [InlineData(false, "hallo komma welt", "de", "hallo, welt")]
    [Trait("Category", "Integration")]
    public Task Dictation_ResolvesFormattingLanguageForEngineTranslation(
        bool translate, string transcript, string reportedLanguage, string expected)
    {
        return BoundedTest.RunAsync(async () =>
        {
            var pipeline = new RecordingPipeline();
            await using var fixture = new OrchestratorCompositionFixture(pipeline: pipeline);
            fixture.Plugin.SupportsTranslation = true;
            fixture.Settings.Update(current => current.WithLanguageHints(["de"]) with
            {
                SpokenFormattingStrategy = SpokenFormattingStrategy.FallbackOnly,
                TranscriptionTask = translate ? "translate" : "transcribe",
            });
            fixture.Plugin.EnqueueText(transcript, reportedLanguage);
            var sessionId = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync());
            Assert.True(sessionId > 0);
            fixture.FeedNonSilentAudio();
            var resultTask = fixture.WaitForResultAsync(sessionId);
            await BoundedTest.WaitAsync(fixture.Orchestrator.StopAsync());
            var result = await BoundedTest.WaitAsync(resultTask);

            Assert.Equal("ready", result.Status);
            Assert.Equal(expected, result.Text);
            Assert.Equal(translate, fixture.Plugin.ReceivedTranslate);
            Assert.NotNull(pipeline.Result);
            Assert.Contains(pipeline.Result.Steps, step => step.Name == PostProcessingStepNames.SpokenFormatting);
            Assert.DoesNotContain(pipeline.Result.Steps, step => step.Name is
                PostProcessingStepNames.SpokenCommands or PostProcessingStepNames.SpokenPunctuation);
        });
    }

    [Theory]
    [InlineData("de", "Wir brauchen zwölf Stühle, neue Zeile, und drei Tische.", "Wir brauchen 12 Stühle\nund 3 Tische.")]
    [InlineData("de", "Der Punkt ist klar neue Zeile Ist das ein Komma Fragezeichen", "Der Punkt ist klar\nIst das ein Komma?")]
    [InlineData("de", "Wir brauchen zwölf Stühle, neue Zeile und drei Tische.", "Wir brauchen 12 Stühle,\nund 3 Tische.")]
    [InlineData("de", "Hallo neuer Absatz Wie geht es dir Fragezeichen. Gut Ausrufezeichen!", "Hallo\n\nWie geht es dir? Gut!")]
    [InlineData("es", "Hola nueva línea mundo nuevo párrafo bien signo de interrogación sí signo de exclamación", "Hola\nmundo\n\nbien? sí!")]
    [InlineData("ru", "Привет новая строка мир новый абзац Как дела вопросительный знак Хорошо восклицательный знак", "Привет\nмир\n\nКак дела? Хорошо!")]
    [InlineData("de", "Hallo new line Welt exclamation point", "Hallo\nWelt!")]
    [InlineData("de", "Hallo Fragezeichen Ausrufezeichen", "Hallo?!")]
    [InlineData("de", "Hallo Ausrufezeichen Fragezeichen", "Hallo!?")]
    [InlineData("de", "Hallo Fragezeichen exclamation point", "Hallo?!")]
    [InlineData("de", "mein_fragezeichen_feld neue zeile_test", "mein_fragezeichen_feld neue zeile_test")]
    [InlineData("en", "Hallo neue Zeile Welt question mark", "Hallo neue Zeile Welt?")]
    [InlineData("fr", "Hallo neue Zeile Welt new line Bonjour", "Hallo neue Zeile Welt\nBonjour")]
    [Trait("Category", "Integration")]
    public Task Automatic_UsesTheSelectedLanguageInDictationAndTextProcessing(
        string language, string transcript, string expected)
    {
        return BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture();
            fixture.Settings.Update(current => current.WithLanguageHints([language]));
            fixture.Plugin.EnqueueText(transcript, language);
            var sessionId = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync());
            fixture.FeedNonSilentAudio();
            var resultTask = fixture.WaitForResultAsync(sessionId);
            await BoundedTest.WaitAsync(fixture.Orchestrator.StopAsync());
            var dictated = await BoundedTest.WaitAsync(resultTask);
            var processed = await fixture.Orchestrator.ProcessTextAsync(new TextProcessingRequest(transcript, language));

            Assert.Equal("ready", dictated.Status);
            Assert.Equal(expected, dictated.Text);
            Assert.Equal(expected, processed.Text);
            Assert.Equal(transcript, processed.RawText);
            Assert.Contains(processed.Steps, step => step.Name == PostProcessingStepNames.SpokenCommands);
            Assert.Contains(processed.Steps, step => step.Name == PostProcessingStepNames.SpokenPunctuation);
            Assert.DoesNotContain(processed.Steps, step => step.Name == PostProcessingStepNames.SpokenFormatting);
        });
    }

    [Theory]
    [InlineData(SpokenFormattingStrategy.NativeOnly, "Hallo Komma Welt neue Zeile Wie Fragezeichen")]
    [InlineData(SpokenFormattingStrategy.Automatic, "Hallo Komma Welt\nWie?")]
    [InlineData(SpokenFormattingStrategy.FallbackOnly, "Hallo, Welt\nWie?")]
    [Trait("Category", "Integration")]
    public Task ProcessText_LanguageOverrideRespectsFormattingStrategy(SpokenFormattingStrategy strategy, string expected)
    {
        return BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture();
            fixture.Settings.Update(current => current.WithLanguageHints(["en"]) with
            {
                SpokenFormattingStrategy = strategy,
            });
            var result = await fixture.Orchestrator.ProcessTextAsync(
                new TextProcessingRequest("Hallo Komma Welt neue Zeile Wie Fragezeichen", "de-DE"));
            Assert.Equal(expected, result.Text);
        });
    }

    [Fact]
    [Trait("Category", "Integration")]
    public Task ProcessText_AutomaticAcceptsTheRequestLanguageWithoutAnEngine()
    {
        return BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture();
            fixture.Settings.Update(current => current with { SelectedModelId = null });
            var result = await fixture.Orchestrator.ProcessTextAsync(
                new TextProcessingRequest("Hallo neue Zeile Welt", "de"));

            Assert.Null(result.EngineProviderId);
            Assert.Equal("Hallo\nWelt", result.Text);
        });
    }

    private sealed class RecordingPipeline : IPostProcessingPipeline
    {
        public PostProcessingResult? Result { get; private set; }

        public async Task<PostProcessingResult> ProcessAsync(string rawText, PipelineOptions options, CancellationToken ct = default)
        {
            Result = await new PostProcessingPipeline().ProcessAsync(rawText, options, ct);
            return Result;
        }
    }
}
