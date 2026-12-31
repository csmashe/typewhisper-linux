using System.Net;
using System.Text;
using System.Text.Json;
using Moq;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Plugin.Cohere;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class CohereSubtitleTests
{
    private const string Transcribe2 = "cohere-transcribe-2.0";

    private const string TwoSentences = """
        {"text":"Hello there, TypeWhisper users. This is it.","duration":"3.0","segments":[],"words":[
          {"word":"Hello","start":0.1,"end":0.4},{"word":"there,","start":0.4,"end":0.7},
          {"word":"TypeWhisper","start":0.75,"end":1.3},{"word":"users.","start":1.3,"end":1.7},
          {"word":"This","start":1.8,"end":2.0},{"word":"is","start":2.0,"end":2.2},{"word":"it.","start":2.2,"end":2.5}]}
        """;

    [Theory]
    [InlineData(Transcribe2)]
    [InlineData("cohere-transcribe-2.0-nano")]
    public async Task WordsWithoutSegments_ExportSubtitles(string model)
    {
        var result = await TranscribeAsync(TwoSentences, model);

        Assert.Equal("Hello there, TypeWhisper users. This is it.", result.Text);
        Assert.Equal(3.0, result.DurationSeconds);
        var segments = HostSegments(result);
        Assert.Equal(
            "1\n00:00:00,100 --> 00:00:01,700\nHello there, TypeWhisper users.\n\n2\n00:00:01,800 --> 00:00:02,500\nThis is it.",
            SubtitleExporter.ToSrt(segments).ReplaceLineEndings("\n").Trim());
        Assert.Equal(
            "WEBVTT\n\n00:00:00.100 --> 00:00:01.700\nHello there, TypeWhisper users.\n\n00:00:01.800 --> 00:00:02.500\nThis is it.",
            SubtitleExporter.ToWebVtt(segments).ReplaceLineEndings("\n").Trim());
    }

    [Fact]
    public async Task Transcribe032026_StillReturnsOnlyTheText()
    {
        var result = await TranscribeAsync("""{"text":"Hello there."}""", "cohere-transcribe-03-2026");

        Assert.Equal("Hello there.", result.Text);
        Assert.Empty(result.Segments);
        Assert.Empty(result.TokenTimings);
    }

    [Fact]
    public async Task SegmentsFromCohere_AreKept()
    {
        var result = await TranscribeAsync(TwoSentences.Replace(
            "\"segments\":[]",
            """
            "segments":[{"text":"Hello there, TypeWhisper","start":0.05,"end":1.3},{"text":"users. This is it.","start":1.3,"end":2.6}]
            """));

        Assert.Equal(
            [new PluginTranscriptionSegment("Hello there, TypeWhisper", 0.05, 1.3), new PluginTranscriptionSegment("users. This is it.", 1.3, 2.6)],
            result.Segments);
        Assert.Equal(["1: Hello there,", "2: TypeWhisper", "2: users. This is it."], LabelLocally(result, 0.72));
    }

    [Fact]
    public async Task LocalSpeakerLabels_KeepWordsApartAndSplitACueBetweenVoices()
    {
        var result = await TranscribeAsync(TwoSentences);

        Assert.Equal(["1: Hello there,", "2: TypeWhisper users.", "2: This is it."], LabelLocally(result, 0.72));
    }

    [Theory]
    [InlineData("""{"word":"Hello","start":null,"end":null},{"word":"there."}""")]
    [InlineData("""{"word":"Hello","start":0,"end":0},{"word":"there.","start":0,"end":0}""")]
    public async Task WithoutAnyUsableTime_OnlyTheTextIsReturned(string words)
    {
        var result = await TranscribeAsync($$"""{"text":"Hello there.","segments":[],"words":[{{words}}]}""");

        Assert.Equal("Hello there.", result.Text);
        Assert.Empty(result.Segments);
        Assert.Empty(result.TokenTimings);
    }

    [Theory]
    [InlineData("null", "null")]
    [InlineData("0", "0")]
    [InlineData("0.5", "0.5")]
    [InlineData("0.9", "0.6")] // Reversed
    [InlineData("0.05", "0.6")] // Before the previous word
    [InlineData("-0.5", "0.6")]
    public async Task WordsWithoutUsableTimes_JoinANeighbour(string start, string end)
    {
        var result = await TranscribeAsync($$"""
            {"text":"Hello big world.","segments":[],"words":[{"word":"Hello","start":0.1,"end":0.4},
              {"word":"big","start":{{start}},"end":{{end}}},{"word":"world.","start":0.7,"end":0.9}]}
            """);

        Assert.Equal([new PluginTranscriptionSegment("Hello big world.", 0.1, 0.9)], result.Segments);
        Assert.Equal(["1: Hello big", "2: world."], LabelLocally(result, 0.65));
    }

    [Fact]
    public async Task APauseOfExactlyThreeQuartersOfASecond_DoesNotEndACue()
    {
        // As doubles, 2.007 - 1.257 is just over 0.75, also when both are multiplied by 1000.
        var result = await TranscribeAsync("""
            {"text":"one two three","words":[{"word":"one","start":1.1,"end":1.257},
              {"word":"two","start":2.007,"end":2.2},{"word":"three","start":2.951,"end":3.2}]}
            """);

        Assert.Equal(["one two", "three"], Texts(result));
    }

    [Fact]
    public async Task ChineseAndJapanese_GetNoSpaces()
    {
        var chinese = await TranscribeAsync("""
            {"text":"今天天气很好，我们去公园散步，然后回家吃饭吧。「明天」再见。","words":[
              {"word":"今天天气很好","start":0,"end":1},{"word":"我们去公园散步","start":1.1,"end":2},
              {"word":"然后回家吃饭吧","start":2.1,"end":3},{"word":"明天","start":3.1,"end":3.5},{"word":"再见","start":3.5,"end":3.9}]}
            """);
        Assert.Equal(["今天天气很好，我们去公园散步，然后回家吃饭吧。", "「明天」再见。"], Texts(chinese));
        Assert.Equal(["1: 今天天气很好，", "2: 我们去公园散步，然后回家吃饭吧。", "2: 「明天」再见。"], LabelLocally(chinese, 1.05));

        var japanese = await TranscribeAsync("""
            {"text":"これはテストです。","words":[{"word":"これは","start":0,"end":0.5},{"word":"テスト","start":0.5,"end":0.9},{"word":"です。","start":0.9,"end":1.2}]}
            """);
        Assert.Equal(["これはテストです。"], Texts(japanese));
    }

    [Theory]
    [InlineData("Hello my friend.", "um|Hello|my|friend.", "um Hello my friend.")]
    [InlineData("大家早上好。", "嗯|大家|早上好。", "嗯大家早上好。")]
    [InlineData("これはテスト。", "えっと、|これは|テスト。", "えっと、これはテスト。")]
    [InlineData("我用电脑。", "嗯|我|用|Linux|电脑。", "嗯我用 Linux 电脑。")]
    [InlineData("안녕하세요 여러분.", "음|안녕하세요|여러분.", "음 안녕하세요 여러분.")]
    public async Task WordsThatDifferFromTheText_AreJoined(string text, string words, string expectedCue)
    {
        var result = await TranscribeAsync(Answer(text, words.Split('|'), 0.4));

        Assert.Equal(text, result.Text);
        Assert.Equal([expectedCue], Texts(result));
    }

    [Fact]
    public async Task AnHourLongAnswer_GivesReadableCues()
    {
        var words = Enumerable.Range(1, 9000).Select(static i => i % 12 == 0 ? $"word{i}." : $"word{i}").ToArray();

        var result = await TranscribeAsync(Answer(string.Join(" ", words), words, 0.4));

        Assert.InRange(result.Segments.Count, 600, 1500);
        Assert.All(result.Segments, static cue =>
        {
            Assert.InRange(cue.Text.Length, 1, 84);
            Assert.InRange(cue.End - cue.Start, 0.001, 6.0001);
        });
        Assert.Equal(result.Text, string.Join(" ", Texts(result)));
        Assert.Equal(words, SpeakerAttribution.Words(HostTokens(result)).Select(static word => word.Text));
    }

    private static IEnumerable<string> Texts(PluginTranscriptionResult result) => result.Segments.Select(static segment => segment.Text);

    private static TranscriptionSegment[] HostSegments(PluginTranscriptionResult result) =>
        result.Segments.Select(static segment => new TranscriptionSegment(segment.Text, segment.Start, segment.End)).ToArray();

    private static TranscriptionSegment[] HostTokens(PluginTranscriptionResult result) =>
        result.TokenTimings.Select(static token => new TranscriptionSegment(token.Text, token.StartSeconds, token.EndSeconds)).ToArray();

    // The steps FileTranscriptionProcessor takes, with a second voice from the given time.
    private static IEnumerable<string> LabelLocally(PluginTranscriptionResult result, double secondVoice)
    {
        var segments = HostSegments(result);
        SpeakerTurn[] turns = [new("a", 0, secondVoice), new("b", secondVoice, 10)];
        Assert.True(SpeakerAttribution.Covers(segments, result.Text));
        var words = SpeakerAttribution.Label(SpeakerAttribution.Words(HostTokens(result)), turns, static number => $"{number}");
        var split = SpeakerAttribution.SplitBySpeaker(segments, words);
        Assert.NotNull(split);
        return split.Select(static piece => $"{piece.Speaker}: {piece.Text}");
    }

    private static string Answer(string text, IEnumerable<string> words, double wordSeconds) =>
        JsonSerializer.Serialize(new
        {
            text,
            segments = Array.Empty<object>(),
            words = words.Select((word, index) => new { word, start = index * wordSeconds, end = (index + 1) * wordSeconds }),
        });

    private static async Task<PluginTranscriptionResult> TranscribeAsync(string json, string model = Transcribe2)
    {
        using var httpClient = new HttpClient(new StubHandler(json));
        using var sut = new CoherePlugin(httpClient);
        var host = new Mock<IPluginHostServices>();
        host.Setup(h => h.LoadSecretAsync("apiKey")).ReturnsAsync("test-key");
        await sut.ActivateAsync(host.Object);
        sut.SelectModel(model);
        return await sut.TranscribeAsync([1, 2, 3], "en", false, null, CancellationToken.None);
    }

    private sealed class StubHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }
}
