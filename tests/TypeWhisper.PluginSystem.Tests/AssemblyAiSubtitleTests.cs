using System.Net;
using System.Text;
using System.Text.Json;
using Moq;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Plugin.AssemblyAi;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class AssemblyAiSubtitleTests
{
    private const string TwoSentences = """
        {"status":"completed","text":"Hello there, TypeWhisper users. This is it.","audio_duration":3,"audio_duration_ms":3000,"words":[
          {"text":"Hello","start":100,"end":400},{"text":"there,","start":400,"end":700},
          {"text":"TypeWhisper","start":750,"end":1300},{"text":"users.","start":1300,"end":1700},
          {"text":"This","start":1800,"end":2000},{"text":"is","start":2000,"end":2200},{"text":"it.","start":2200,"end":2500}]}
        """;

    [Theory]
    [InlineData("assemblyai-stt-3-7", "live", null, false)]
    [InlineData("universal-2", "live", "en", false)]
    [InlineData("assemblyai-stt-3-7", "async", "en", false)]
    [InlineData("assemblyai-stt-3-7", "live", "en", true)]
    [InlineData("assemblyai-stt-3-7", "sync", "en", true)]
    public async Task AsyncAnswers_ExportTheSameSubtitlesAsSync(string model, string mode, string? language, bool syncFails)
    {
        var (sync, _) = await TranscribeAsync("assemblyai-stt-3-7", "live", "en", syncFails: false);
        var (result, paths) = await TranscribeAsync(model, mode, language, syncFails);

        Assert.Equal("/v2/transcript/t1", paths[^1]);
        Assert.Equal(syncFails, paths.Contains("/v1/transcribe"));
        Assert.Equal("Hello there, TypeWhisper users. This is it.", result.Text);
        Assert.Equal(sync.Segments, result.Segments);
        var srt = SubtitleExporter.ToSrt(
            result.Segments.Select(static segment => new TranscriptionSegment(segment.Text, segment.Start, segment.End)).ToArray());
        Assert.Equal(
            "1\n00:00:00,100 --> 00:00:01,700\nHello there, TypeWhisper users.\n\n2\n00:00:01,800 --> 00:00:02,500\nThis is it.",
            srt.ReplaceLineEndings("\n").Trim());
    }

    [Theory]
    [InlineData("""{"text":"Hello there."}""")]
    [InlineData("""{"text":"Hello there.","words":null}""")]
    [InlineData("""{"text":"Hello there.","words":[]}""")]
    [InlineData("""{"text":"Hello there.","words":[{"text":"Hello","start":null,"end":null},{"text":"there."}]}""")]
    public void WithoutTimedWords_OnlyTheTextIsReturned(string json)
    {
        var result = Parse(json);

        Assert.Equal("Hello there.", result.Text);
        Assert.Empty(result.Segments);
    }

    [Theory]
    [InlineData("null", "null")]
    [InlineData("500", "500")]
    [InlineData("0", "0")]
    [InlineData("-5", "600")]
    [InlineData("900", "600")]
    [InlineData("50", "600")]
    public void WordsWithoutUsableTimes_JoinANeighbour(string start, string end)
    {
        var bad = $"\"start\":{start},\"end\":{end}";

        var middle = Parse($$"""
            {"text":"你好世界。","words":[{"text":"你好","start":100,"end":400},{"text":"世",{{bad}}},{"text":"界。","start":700,"end":900}]}
            """);
        Assert.Equal([new PluginTranscriptionSegment("你好世界。", 0.1, 0.9)], middle.Segments);

        var last = Parse($$"""{"text":"Hello there.","words":[{"text":"Hello","start":100,"end":400},{"text":"there.",{{bad}}}]}""");
        Assert.Equal([new PluginTranscriptionSegment("Hello there.", 0.1, 0.4)], last.Segments);
    }

    [Fact]
    public void WordsWithoutTimes_JoinTheirOwnSentence()
    {
        var result = Parse("""
            {"text":"Well, this is one whole sentence. And another one.","words":[
              {"text":"Well,"},{"text":"this","start":100,"end":300},{"text":"is","start":300,"end":400},
              {"text":"one","start":400,"end":500},{"text":"whole","start":500,"end":700},{"text":"sentence.","start":700,"end":1100},
              {"text":"And"},{"text":"another","start":1300,"end":1600},{"text":"one."}]}
            """);

        Assert.Equal(["Well, this is one whole sentence.", "And another one."], Texts(result));
        Assert.Equal([0.1, 1.3], result.Segments.Select(static segment => segment.Start));
    }

    [Fact]
    public void Cues_EndAtAPause()
    {
        var result = Parse("""
            {"text":"one two three","words":[{"text":"one","start":0,"end":500},
              {"text":"two","start":1250,"end":1500},{"text":"three","start":2251,"end":2500}]}
            """);

        Assert.Equal(["one two", "three"], Texts(result));
    }

    [Theory]
    [InlineData(500, 3, 6.0)] // 12 words of 500 ms fill six seconds.
    [InlineData(100, 9, 0.8)] // 8 words of 9 characters and their spaces fill 79 characters.
    public void Cues_StayWithinSixSecondsAnd84Characters(int wordMilliseconds, int wordLength, double firstEnd)
    {
        var result = Parse(Answer(Enumerable.Repeat(new string('a', wordLength), 40), wordMilliseconds));

        Assert.Equal(firstEnd, result.Segments[0].End, 3);
        Assert.All(result.Segments, AssertReadable);
        Assert.Equal(result.Text, string.Join(" ", Texts(result)));
    }

    [Fact]
    public void Cues_KeepTheTranscriptsSpacingAndPunctuation()
    {
        var chinese = Parse("""
            {"text":"今天天气很好，我们去公园散步，然后回家吃饭吧。「明天」再见。","words":[
              {"text":"今天天气很好","start":0,"end":1000},{"text":"我们去公园散步","start":1100,"end":2000},
              {"text":"然后回家吃饭吧","start":2100,"end":3000},{"text":"明天","start":3100,"end":3500},{"text":"再见","start":3500,"end":3900}]}
            """);
        Assert.Equal(["今天天气很好，我们去公园散步，然后回家吃饭吧。", "「明天」再见。"], Texts(chinese));

        var japanese = Parse("""
            {"text":"これはテストです。","words":[{"text":"これは","start":0,"end":500},{"text":"テスト","start":500,"end":900},{"text":"です。","start":900,"end":1200}]}
            """);
        Assert.Equal(["これはテストです。"], Texts(japanese));
    }

    [Fact]
    public void Cues_EndAtAQuestionMarkSetApartBySpace()
    {
        var result = Parse("""
            {"text":"Vous êtes prêts pour le départ ? On y va.","words":[
              {"text":"Vous","start":0,"end":200},{"text":"êtes","start":200,"end":400},{"text":"prêts","start":400,"end":600},
              {"text":"pour","start":600,"end":800},{"text":"le","start":800,"end":900},{"text":"départ","start":900,"end":1300},
              {"text":"On","start":1400,"end":1500},{"text":"y","start":1500,"end":1600},{"text":"va","start":1600,"end":1800}]}
            """);

        Assert.Equal(["Vous êtes prêts pour le départ ?", "On y va."], Texts(result));
    }

    [Theory]
    [InlineData("en")] // Sync
    [InlineData(null)] // Async
    public async Task LocalSpeakerLabels_SplitACueBetweenVoices(string? language)
    {
        var (result, paths) = await TranscribeAsync("assemblyai-stt-3-7", "live", language, syncFails: false);

        Assert.Equal(language is not null, paths.Contains("/v1/transcribe"));
        Assert.Equal(["1: Hello there,", "2: TypeWhisper users.", "2: This is it."], LabelLocally(result, 0.72));
    }

    [Fact]
    public void LocalSpeakerLabels_KeepUntimedWordsAndUnspacedText()
    {
        var result = Parse("""
            {"text":"今天天气很好，我们去公园散步，然后回家吃饭吧。「明天」再见。","words":[
              {"text":"今天天气很好","start":0,"end":1000},{"text":"我们去公园散步"},
              {"text":"然后回家吃饭吧","start":1100,"end":2000},{"text":"明天","start":2100,"end":2500},{"text":"再见","start":2500,"end":2900}]}
            """);

        Assert.Equal(["1: 今天天气很好，我们去公园散步，", "2: 然后回家吃饭吧。", "2: 「明天」再见。"], LabelLocally(result, 1.05));
    }

    [Fact]
    public void LocalSpeakerLabels_KeepAWordSentInPiecesWhole()
    {
        var result = Parse("""
            {"text":"A well-known fact.","words":[{"text":"A","start":0,"end":200},{"text":"well","start":200,"end":500},
              {"text":"-known","start":500,"end":900},{"text":"fact.","start":1000,"end":1400}]}
            """);

        Assert.Equal(["1: A well-known", "2: fact."], LabelLocally(result, 0.95));
    }

    // The steps FileTranscriptionProcessor takes, with a second voice from the given time.
    private static IEnumerable<string> LabelLocally(PluginTranscriptionResult result, double secondVoice)
    {
        var segments = result.Segments.Select(static segment => new TranscriptionSegment(segment.Text, segment.Start, segment.End)).ToArray();
        var words = SpeakerAttribution.Words(
            result.TokenTimings.Select(static token => new TranscriptionSegment(token.Text, token.StartSeconds, token.EndSeconds)).ToArray());
        SpeakerTurn[] turns = [new("a", 0, secondVoice), new("b", secondVoice, 10)];
        Assert.True(SpeakerAttribution.Covers(segments, result.Text));
        var split = SpeakerAttribution.SplitBySpeaker(segments, SpeakerAttribution.Label(words, turns, static number => $"{number}"));
        Assert.NotNull(split);
        return split.Select(static piece => $"{piece.Speaker}: {piece.Text}");
    }

    [Fact]
    public void WordsMissingFromTheText_AreJoined()
    {
        var result = Parse("""
            {"text":"Something else.","words":[{"text":"Hello","start":0,"end":400},{"text":"there.","start":400,"end":900}]}
            """);

        Assert.Equal("Something else.", result.Text);
        Assert.Equal(["Hello there."], Texts(result));
    }

    [Fact]
    public void SpeakerLabels_UseUtterancesAndFallBackToWords()
    {
        const string words = """
            "words":[{"text":"Hello","start":0,"end":400},{"text":"there.","start":400,"end":900}]
            """;

        var labelled = Parse($$"""
            {"text":"Hello there.",{{words}},"utterances":[{"speaker":"A","text":"Hello there.","start":0,"end":900}]}
            """, speakerLabels: true);
        Assert.Equal("Speaker A: Hello there.", labelled.Text);
        Assert.Equal(["Speaker A: Hello there."], Texts(labelled));
        Assert.Empty(labelled.TokenTimings);

        var unlabelled = Parse($$"""{"text":"Hello there.",{{words}},"utterances":null}""", speakerLabels: true);
        Assert.Equal("Hello there.", unlabelled.Text);
        Assert.Equal(["Hello there."], Texts(unlabelled));
    }

    [Fact]
    public void AnHourLongAnswer_GivesReadableCues()
    {
        var json = Answer(Enumerable.Range(1, 9000).Select(static i => i % 12 == 0 ? $"word{i}." : $"word{i}"), 400);

        var result = Parse(json);

        Assert.InRange(result.Segments.Count, 600, 1500);
        Assert.All(result.Segments, AssertReadable);
        Assert.Equal(result.Text, string.Join(" ", Texts(result)));
    }

    private static void AssertReadable(PluginTranscriptionSegment cue)
    {
        Assert.InRange(cue.Text.Length, 1, 84);
        Assert.InRange(cue.End - cue.Start, 0.001, 6.0001);
    }

    private static IEnumerable<string> Texts(PluginTranscriptionResult result) => result.Segments.Select(static segment => segment.Text);

    private static PluginTranscriptionResult Parse(string json, bool speakerLabels = false)
    {
        using var doc = JsonDocument.Parse(json);
        return AssemblyAiPlugin.ParseCompleted(doc.RootElement, speakerLabels);
    }

    private static string Answer(IEnumerable<string> words, int wordMilliseconds)
    {
        var timed = words.Select((text, index) => new { text, start = index * wordMilliseconds, end = (index + 1) * wordMilliseconds }).ToArray();
        return JsonSerializer.Serialize(new { text = string.Join(" ", timed.Select(static word => word.text)), words = timed });
    }

    private static async Task<(PluginTranscriptionResult Result, List<string> Paths)> TranscribeAsync(
        string model, string mode, string? language, bool syncFails)
    {
        var handler = new StubHandler(syncFails);
        using var httpClient = new HttpClient(handler);
        using var sut = new AssemblyAiPlugin(httpClient);
        var host = new Mock<IPluginHostServices>();
        host.Setup(h => h.LoadSecretAsync("api-key")).ReturnsAsync("aai-key");
        await sut.ActivateAsync(host.Object);
        sut.SelectModel(model);
        await sut.SetSettingValueAsync("transcriptionMode", mode);
        var result = await sut.TranscribeAsync([1, 2, 3], language, false, null, CancellationToken.None);
        // The deletion in the background adds a path too.
        await sut.FirstCleanupTries;
        return (result, handler.Paths);
    }

    private sealed class StubHandler(bool syncFails) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Paths.Add(path);
            var status = path == "/v1/transcribe" && syncFails ? HttpStatusCode.InternalServerError : HttpStatusCode.OK;
            var json = path switch
            {
                "/v2/upload" => """{"upload_url":"https://cdn.example/audio"}""",
                "/v2/transcript" => """{"id":"t1"}""",
                _ => TwoSentences,
            };
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }
}
