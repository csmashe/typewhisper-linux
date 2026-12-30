using System.Text.Json;
using Moq;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.Plugin.Soniox;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.PluginSystem.Tests;

public partial class SonioxPluginTests
{
    private static readonly string[] s_documentedLanguages =
    [
        "af", "ar", "az", "be", "bg", "bn", "bs", "ca", "cs", "cy", "da", "de", "el", "en", "es", "et",
        "eu", "fa", "fi", "fr", "gl", "gu", "he", "hi", "hr", "hu", "id", "is", "it", "ja", "kk", "kn",
        "ko", "lt", "lv", "mk", "ml", "mr", "ms", "nl", "no", "pa", "pl", "pt", "ro", "ru", "sk", "sl",
        "sq", "sr", "su", "sv", "sw", "ta", "te", "th", "tl", "tr", "uk", "ur", "uz", "vi", "zh",
    ];

    [Fact]
    public void SupportedLanguages_AreTheDocumentedOnes()
    {
        var sut = new SonioxPlugin();

        Assert.Equal(s_documentedLanguages, sut.SupportedLanguages.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void DictationPage_OffersEverySupportedLanguage()
    {
        var sut = new SonioxPlugin();

        var codes = DictationSectionViewModel.CreateLanguageChoices(sut.SupportedLanguages)
            .Select(option => option.Code)
            .ToList();

        Assert.Equal("auto", codes[0]);
        Assert.Equal(s_documentedLanguages, codes.Skip(1).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("de-DE", new[] { "de-DE" }, new[] { "de" })]
    [InlineData("pt-BR", new[] { "pt-BR" }, new[] { "pt" })]
    [InlineData("de", new[] { "de", "yue", "en-US" }, new[] { "de", "en" })]
    [InlineData("auto", new string[0], new string[0])]
    public async Task HostLanguageSelection_SendsOnlyCodesSonioxAccepts(
        string language, string[] hints, string[] expected)
    {
        Assert.True(LanguageSelection.TryParse(language, out var selection));
        string[]? batchHints = null;
        IReadOnlyList<string>? liveHints = null;
        using var httpClient = new HttpClient(new SonioxFlowHandler(createBody =>
        {
            using var doc = JsonDocument.Parse(createBody);
            batchHints = doc.RootElement.TryGetProperty("language_hints", out var sent)
                ? [.. sent.EnumerateArray().Select(hint => hint.GetString()!)]
                : [];
        }));
        var sut = new SonioxPlugin(httpClient, pollDelay: TimeSpan.Zero, maxPollAttempts: 2);
        sut.ConnectStreaming = (_, _, _, sent, _, _) =>
        {
            liveHints = sent;
            return Task.FromResult(Mock.Of<IStreamingSession>());
        };
        await sut.ActivateAsync(new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } });

        await sut.TranscribeAsync([1, 2, 3], selection, hints, translate: false, prompt: null, CancellationToken.None);
        await sut.LastCleanupTask;
        await using var session = await sut.StartStreamingAsync(selection, hints, prompt: null, CancellationToken.None);

        Assert.Equal<string>(expected, batchHints!);
        Assert.Equal<string>(expected, liveHints!);
    }

    [Theory]
    [InlineData("la")]
    [InlineData("yue")]
    public async Task HostLanguageSelection_RefusesAnUnsupportedLanguageBeforeSending(string language)
    {
        var selection = LanguageSelection.Explicit(language);
        var requests = 0;
        var connections = 0;
        using var httpClient = new HttpClient(new CapturingHandler((_, _) =>
        {
            requests++;
            return NoContentResponse();
        }));
        var sut = new SonioxPlugin(httpClient, pollDelay: TimeSpan.Zero, maxPollAttempts: 2);
        sut.ConnectStreaming = (_, _, _, _, _, _) =>
        {
            connections++;
            return Task.FromResult(Mock.Of<IStreamingSession>());
        };
        await sut.ActivateAsync(new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } });

        var batch = await Assert.ThrowsAsync<TranscriptionLanguageNotSupportedException>(() =>
            sut.TranscribeAsync([1, 2, 3], selection, [language], translate: false, prompt: null, CancellationToken.None));
        var live = await Assert.ThrowsAsync<TranscriptionLanguageNotSupportedException>(() =>
            sut.StartStreamingAsync(selection, [language], prompt: null, CancellationToken.None));

        Assert.Contains($"'{language}'", batch.Message);
        Assert.Contains($"'{language}'", live.Message);
        Assert.Equal(0, requests);
        Assert.Equal(0, connections);
    }
}
