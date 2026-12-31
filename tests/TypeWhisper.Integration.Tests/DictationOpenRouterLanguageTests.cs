using System.Net;
using System.Text;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Models;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Plugin.OpenRouter;
using Xunit;

namespace TypeWhisper.Integration.Tests;

/// <summary>Dictations answered by the real OpenRouter plugin, with a scripted server behind it.</summary>
public sealed class DictationOpenRouterLanguageTests
{
    private const string SpokenText = "Guten Morgen, bis bald.";

    [Theory]
    [CombinatorialLanguages("de", "German", "de-DE", "de_AT")]
    [Trait("Category", "Integration")]
    public Task GermanSpeechWithGermanTarget_IsInsertedUnchanged(
        string reported, string chosenLanguage, bool llmAvailable) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = CreateFixture(chosenLanguage, "de", llmAvailable);

            var result = await DictateAsync(fixture, Answer($"\"{reported}\""));

            Assert.Equal("ready", result.Status);
            AssertInserted(fixture, SpokenText);
            Assert.Equal(0, LlmCalls(fixture));
            Assert.StartsWith("de", Assert.Single(fixture.History.Records).Language);
        });

    [Theory]
    [CombinatorialLanguages("de", "German", "unknown")]
    [Trait("Category", "Integration")]
    public Task NoTarget_IsInsertedUnchanged(string reported, string chosenLanguage, bool llmAvailable) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = CreateFixture(chosenLanguage, null, llmAvailable);

            await DictateAsync(fixture, Answer($"\"{reported}\""));

            AssertInserted(fixture, SpokenText);
            Assert.Equal(0, LlmCalls(fixture));
        });

    [Theory]
    [InlineData("auto")]
    [InlineData("de")]
    [Trait("Category", "Integration")]
    public Task OtherTarget_IsTranslatedFromTheReportedLanguage(string chosenLanguage) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = CreateFixture(chosenLanguage, "fr", llmAvailable: true);
            fixture.Llm.EnqueueStream("Bonjour.");

            await DictateAsync(fixture, Answer("\"German\""));

            AssertInserted(fixture, "Bonjour.");
            Assert.Contains("from de to fr", Assert.Single(fixture.Llm.Prompts).User);
        });

    [Theory]
    [InlineData("\"unknown\"")]
    [InlineData("42")]
    [InlineData("null")]
    [Trait("Category", "Integration")]
    public Task NoLanguageReported_KeepsTheChosenLanguage(string reportedJson) => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = CreateFixture("de", "de", llmAvailable: false);

        await DictateAsync(fixture, Answer(reportedJson));

        AssertInserted(fixture, SpokenText);
        Assert.Equal("de", Assert.Single(fixture.History.Records).Language);
    });

    [Theory]
    [InlineData("\"unknown\"")]
    [InlineData("42")]
    [InlineData("null")]
    [Trait("Category", "Integration")]
    public Task NoLanguageReportedUnderAuto_SaysSo(string reportedJson) => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = CreateFixture("auto", "de", llmAvailable: false);

        var result = await DictateAsync(fixture, Answer(reportedJson));

        Assert.Equal("failed", result.Status);
        Assert.Equal(Loc.Instance["Translation.SourceLanguageUnknown"], result.Message);
        Assert.Empty(fixture.InsertionPlatform.Typed);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task AnswerWithoutText_IsKeptInHistoryAsFailed() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = CreateFixture("auto", null, llmAvailable: false);

        var result = await DictateAsync(fixture, """{"error":{"message":"Provider overloaded"}}""");

        Assert.Equal("failed", result.Status);
        Assert.Contains("Provider overloaded", result.Message);
        var record = Assert.Single(fixture.History.Records);
        Assert.Equal(TranscriptionRecordStatus.TranscriptionFailed, record.Status);
        Assert.Contains("Provider overloaded", record.FailureMessage);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task EmptyText_StaysSilence() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = CreateFixture("auto", "de", llmAvailable: true);

        var result = await DictateAsync(fixture, """{"text":"","language":"de"}""");

        Assert.Equal("discarded", result.Status);
        Assert.Empty(fixture.History.Records);
    });

    private static string Answer(string languageJson) =>
        $$"""{"text":"{{SpokenText}}","language":{{languageJson}},"duration":1}""";

    private static void AssertInserted(OrchestratorCompositionFixture fixture, string text) =>
        Assert.Equal(text, Assert.Single(fixture.InsertionPlatform.Typed).TrimEnd());

    private static int LlmCalls(OrchestratorCompositionFixture fixture) =>
        fixture.Llm.BatchCalls + fixture.Llm.StreamCalls;

    private static OrchestratorCompositionFixture CreateFixture(
        string chosenLanguage, string? target, bool llmAvailable)
    {
        var fixture = new OrchestratorCompositionFixture();
        fixture.Llm.IsAvailable = llmAvailable;
        fixture.Settings.Update(current => current with
        {
            Language = chosenLanguage,
            TranslationTargetLanguage = target,
        });
        return fixture;
    }

    private static async Task<DictationSessionResult> DictateAsync(
        OrchestratorCompositionFixture fixture, string answerJson)
    {
        using var httpClient = new HttpClient(new AnswerHandler(answerJson));
        using var openRouter = new OpenRouterPlugin(httpClient);
        await openRouter.SetApiKeyAsync("test-key");
        // ReSharper disable AccessToDisposedClosure -- the dictation ends before both are disposed.
        fixture.Plugin.EnqueueResult(ct => openRouter.TranscribeAsync(
            [1], fixture.Plugin.ReceivedLanguages[^1], false, null, ct));
        // ReSharper restore AccessToDisposedClosure

        var session = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync());
        fixture.FeedNonSilentAudio();
        await BoundedTest.WaitAsync(fixture.Orchestrator.StopAsync());
        return await fixture.WaitForResultAsync(session);
    }

    /// <summary>Each reported language with Auto and German chosen, with and without an LLM provider.</summary>
    private sealed class CombinatorialLanguagesAttribute(params string[] reported) : Xunit.Sdk.DataAttribute
    {
        public override IEnumerable<object[]> GetData(System.Reflection.MethodInfo testMethod) =>
            from language in reported
            from chosen in (string[])["auto", "de"]
            from llmAvailable in (bool[])[false, true]
            select new object[] { language, chosen, llmAvailable };
    }

    private sealed class AnswerHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
    }
}
