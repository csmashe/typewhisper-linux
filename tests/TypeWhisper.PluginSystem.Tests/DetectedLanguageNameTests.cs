using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginSystem.Tests;

/// <summary>Covers speech servers that report the detected language as an English name.</summary>
public sealed class DetectedLanguageNameTests
{
    [Theory]
    [InlineData("english", "en")]
    [InlineData("German", "de")]
    [InlineData("FRENCH", "fr")]
    [InlineData(" Spanish ", "es")]
    [InlineData("haitian creole", "ht")]
    [InlineData("cantonese", "yue")]
    [InlineData("javanese", "jw")]
    [InlineData("Mandarin", "zh")]
    [InlineData("castilian", "es")]
    [InlineData("flemish", "nl")]
    [InlineData("Filipino", "fil")]
    public void LanguageName_BecomesItsCode(string reported, string expected) =>
        AssertDetectedLanguage(reported, expected);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("auto")]
    [InlineData("forced")]
    [InlineData("en")]
    [InlineData("EN")]
    [InlineData(" en ")]
    [InlineData("en-US")]
    [InlineData("zh_TW")]
    [InlineData("jv")]
    [InlineData("multi")]
    [InlineData("Klingon")]
    public void OtherValues_StayUnchanged(string? reported) => AssertDetectedLanguage(reported, reported);

    [Theory]
    [InlineData("english", "en", "The color is grey. I have twenty three apples.", "The colour is grey. I have 23 apples.")]
    [InlineData("German", "de", "Die Straße ist groß.", "Die Strasse ist gross.")]
    public async Task ServerReportingALanguageName_StillGetsTheChosenSpelling(
        string reported, string expectedLanguage, string text, string expectedText)
    {
        var transcription = OpenAiTranscriptionHelper.ParseTranscriptionResponse(
            $$"""{"text":"{{text}}","language":"{{reported}}","duration":1.0}""");

        var processed = await new PostProcessingPipeline().ProcessAsync(
            transcription.Text,
            new PipelineOptions
            {
                DetectedLanguage = transcription.DetectedLanguage,
                TranscriptionNumberNormalizationEnabled = true,
                EnglishOutputVariant = EnglishOutputVariant.UnitedKingdom,
                GermanOutputVariant = GermanOutputVariant.Switzerland,
            },
            CancellationToken.None);

        Assert.Equal(expectedText, processed.Text);
        Assert.Equal(expectedLanguage, transcription.DetectedLanguage);
    }

    private static void AssertDetectedLanguage(string? reported, string? expected)
    {
        Assert.Equal(expected, new PluginTranscriptionResult("text", reported, 1, null).DetectedLanguage);
        // ReSharper disable once WithExpressionInsteadOfInitializer -- covers plugins that set it through "with"
        Assert.Equal(expected,
            (new PluginTranscriptionResult("text", null, 1, null) with { DetectedLanguage = reported }).DetectedLanguage);
        Assert.Equal(expected, new StreamingTranscriptEvent("text", true) { DetectedLanguage = reported }.DetectedLanguage);
    }
}
