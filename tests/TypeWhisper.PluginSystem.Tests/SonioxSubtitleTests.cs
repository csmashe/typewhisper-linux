using System.Net;
using System.Text;
using System.Text.Json;
using Moq;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Plugin.Soniox;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginSystem.Tests;

/// <summary>Soniox answers whose tokens are pieces of words, through transcription and the SRT and VTT export.</summary>
public sealed class SonioxSubtitleTests
{
    // "Beau", "ti", "ful" and " ", "do", "ing" are Soniox's own examples.
    private static readonly string[] s_pieces = Repeat(8, " beau", "ti", "ful", " do", "ing");
    private static readonly string[] s_wholeWords = Repeat(8, " beautiful", " doing");

    public static TheoryData<string[], int> WordsAtTheLimits => new()
    {
        { s_pieces, 80 },
        { s_pieces, 370 },
        { Repeat(8, " ", "beau", "ti", "ful", " ", "do", "ing"), 60 },
        { s_wholeWords, 200 },
        { s_wholeWords, 700 },
        { Repeat(12, " 안녕", "하세요", " 오늘", "은", " 날씨", "가"), 70 },
        { ["How", " are", " you", " do", "ing", "?"], 200 },
    };

    [Theory]
    [MemberData(nameof(WordsAtTheLimits))]
    public async Task Subtitles_BreakOnlyBetweenWords(string[] pieces, int pieceMs)
    {
        var cues = await ExportAsync(pieces, pieceMs);

        Assert.Equal(
            string.Concat(pieces).Split(' ', StringSplitOptions.RemoveEmptyEntries),
            cues.SelectMany(cue => cue.Split(' ')));
    }

    public static TheoryData<string[], string[]> Sentences => new()
    {
        {
            ["We", " walked", " to", " the", " park", " today", ".", " Tomorrow", " we", " will", " see", " a", " new", " film", "."],
            ["We walked to the park today.", "Tomorrow we will see a new film."]
        },
        {
            ["今日", "は", "とても", "天気", "が", "いい", "ので", "公園", "まで", "歩き", "ました", "。", "明日", "は", "友達", "と", "一緒", "に", "新しい", "映画", "を", "見", "に", "行き", "ます", "。"],
            ["今日はとても天気がいいので公園まで歩きました。", "明日は友達と一緒に新しい映画を見に行きます。"]
        },
        {
            ["你", "昨天", "有没有", "和", "朋友", "一起", "去", "新开", "的", "那家", "图书馆", "看书", "？", "我们", "下个", "星期", "打算", "坐", "火车", "去", "北京", "参观", "故宫", "和", "长城", "！"],
            ["你昨天有没有和朋友一起去新开的那家图书馆看书？", "我们下个星期打算坐火车去北京参观故宫和长城！"]
        },
        // Closing quotes and brackets stay with their sentence, opening ones with the next.
        {
            ["彼は", "昨日", "とても", "大きな", "声", "で", "「", "明日", "も", "必ず", "来", "ます", "。", "」", "「", "本当", "に", "？", "」", "と", "言い", "ました", "。"],
            ["彼は昨日とても大きな声で「明日も必ず来ます。」", "「本当に？」と言いました。"]
        },
        {
            ["He", " asked", " (", "very", " quietly", "?", ")", " \"", "Are", " you", " do", "ing", " it", " well", "?", "\"", " Yes", "."],
            ["He asked (very quietly?)", "\"Are you doing it well?\"", "Yes."]
        },
        {
            ["Pourquoi", " es", "-tu", " parti", " hier", " ?", " Je", " ne", " sais", " pas", "."],
            ["Pourquoi es-tu parti hier ?", "Je ne sais pas."]
        },
        {
            ["Il", " a", " demandé", " :", " «", " Ça", " va", " ?", " »", " Puis", " il", " est", " parti", "."],
            ["Il a demandé : « Ça va ? »", "Puis il est parti."]
        },
        // The next speaker or language starts without a space.
        {
            ["How", " are", " you", " do", "ing", " now", "?", "I", " am", " fan", "tastic", "."],
            ["How are you doing now?", "I am fantastic."]
        },
        {
            ["I", " am", " do", "ing", " very", " well", ".", "That", " is", " fan", "tastic", "."],
            ["I am doing very well.", "That is fantastic."]
        },
        {
            ["Please", " leave", " the", " decision", " to", " me", ".", "I", " can", " do", " it", "."],
            ["Please leave the decision to me.", "I can do it."]
        },
        {
            ["I", " have", " been", " wait", "ing", " for", " hours", ".", "안녕", "하세요", "."],
            ["I have been waiting for hours.", "안녕하세요."]
        },
        {
            ["あなた", "は", "いつ", "この", "大きな", "家", "に", "引っ越", "して", "来た", "の", "です", "か", "？", "2026", "年", "です", "。"],
            ["あなたはいつこの大きな家に引っ越して来たのですか？", "2026年です。"]
        },
        {
            ["The", " program", " requires", " a", " Ph.", "D."],
            ["The program requires a Ph.D."]
        },
        {
            ["The", " ticket", " now", " costs", " about", " 3", ".", "5", " euros", "."],
            ["The ticket now costs about 3.5 euros."]
        },
        {
            ["Please", " have", " a", " look", " at", " example", ".", "com", " today", "."],
            ["Please have a look at example.com today."]
        },
    };

    [Theory]
    [MemberData(nameof(Sentences))]
    public async Task Subtitles_EndWithTheSentence(string[] pieces, string[] expected) =>
        Assert.Equal(expected, await ExportAsync(pieces, 200));

    public static TheoryData<string[], int> UnspacedText => new()
    {
        { Repeat(12, "今日", "は", "天気", "が", "いい", "ので", "、"), 60 },
        { Repeat(14, "iPh", "one", "を", "使", "って", "、", "Web", "を", "見", "ます", "。"), 90 },
        { Repeat(20, "วัน", "นี้", "อ", "า", "กาศ", "ดี", "มาก"), 60 },
        { [.. Repeat(10, " are", " you"), " well", "?"], 280 },
        { [.. Repeat(11, " are", " you"), " well", " ?"], 250 },
        { ["See ", .. Repeat(30, "abcd", "e"), "!", " now"], 40 },
        { ["See ", .. Repeat(6, "abcd", "e"), " now"], 700 },
    };

    [Theory]
    [MemberData(nameof(UnspacedText))]
    public async Task Subtitles_KeepTheLimitsAndNeverStartWithPunctuation(string[] pieces, int pieceMs)
    {
        var cues = await ExportAsync(pieces, pieceMs);

        Assert.True(cues.Length > 1);
        Assert.Equal(WithoutSpaces(string.Concat(pieces)), WithoutSpaces(string.Concat(cues)));
        Assert.All(cues, cue =>
        {
            Assert.InRange(cue.Length, 1, 85);
            Assert.False(char.IsPunctuation(cue[0]), cue);
            Assert.NotEqual('า', cue[0]);
        });
        Assert.DoesNotContain(cues, cue => cue.EndsWith("iPh", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task PieceWithoutDuration_KeepsItsText(int index)
    {
        string[] pieces = ["Beau", "ti", "ful", " day", "."];
        var tokens = Tokens(pieces, 200);
        tokens[index] = tokens[index] with { EndMs = tokens[index].StartMs };

        var segment = Assert.Single((await TranscribeAsync(pieces, tokens)).Segments);

        Assert.Equal("Beautiful day.", segment.Text);
        Assert.Equal(index == 0 ? 0.2 : 0, segment.Start);
        Assert.Equal(index == 4 ? 0.8 : 1, segment.End);
    }

    [Fact]
    public async Task PunctuationBeforeAPause_IsNoSubtitle()
    {
        string[] pieces = ["...", " Well", " (", "yes", ")", " ("];
        int[] starts = [0, 2000, 4000, 6000, 8000, 10000];

        var result = await TranscribeAsync(pieces, pieces.Select((piece, i) => new Token(piece, starts[i], starts[i] + 200)).ToArray());

        Assert.Equal(["Well", "(yes)"], result.Segments.Select(segment => segment.Text));
        Assert.Equal("... Well (yes) (", result.Text);
    }

    [Fact]
    public async Task SpeakerLabelledText_KeepsTheWords()
    {
        var result = await TranscribeAsync(s_pieces, Tokens(s_pieces, 80));

        var labelled = SpeakerAttribution.Label(Segments(result), [new SpeakerTurn("S1", 0, 100)], n => $"Speaker {n}");

        Assert.True(labelled.Count > 1);
        Assert.Equal(result.Text, Assert.Single(SpeakerAttribution.Paragraphs(labelled)).Text);
    }

    private static string[] Repeat(int times, params string[] pieces) =>
        Enumerable.Repeat(pieces, times).SelectMany(p => p).ToArray();

    private static string WithoutSpaces(string text) => text.Replace(" ", "", StringComparison.Ordinal);

    private static TranscriptionSegment[] Segments(PluginTranscriptionResult result) =>
        result.Segments.Select(s => new TranscriptionSegment(s.Text, s.Start, s.End)).ToArray();

    private static async Task<string[]> ExportAsync(string[] pieces, int pieceMs)
    {
        var result = await TranscribeAsync(pieces, Tokens(pieces, pieceMs));
        Assert.Equal(string.Concat(pieces).Trim(), result.Text);
        Assert.All(result.Segments, segment => Assert.InRange(segment.End - segment.Start, 0.01, 6.001));

        var cues = CueTexts(SubtitleExporter.ToSrt(Segments(result)));
        Assert.Equal(cues, CueTexts(SubtitleExporter.ToWebVtt(Segments(result))));
        return cues;
    }

    private static string[] CueTexts(string file)
    {
        var lines = file.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
        return lines.Where((_, i) => i > 0 && lines[i - 1].Contains("-->", StringComparison.Ordinal)).ToArray();
    }

    private sealed record Token(string Text, int StartMs, int EndMs);

    private static Token[] Tokens(string[] pieces, int pieceMs) =>
        pieces.Select((piece, i) => new Token(piece, i * pieceMs, (i + 1) * pieceMs)).ToArray();

    private static async Task<PluginTranscriptionResult> TranscribeAsync(string[] pieces, Token[] tokens)
    {
        var transcript = JsonSerializer.Serialize(new
        {
            id = "t",
            text = string.Concat(pieces).Trim(),
            tokens = tokens.Select(token => new { text = token.Text, start_ms = token.StartMs, end_ms = token.EndMs }),
        });
        using var http = new HttpClient(new StandInHandler(transcript));
        var sut = new SonioxPlugin(http, pollDelay: TimeSpan.Zero, maxPollAttempts: 3);
        var host = new Mock<IPluginHostServices>();
        host.Setup(h => h.LoadSecretAsync("api-key")).ReturnsAsync("stand-in");
        await sut.ActivateAsync(host.Object);
        var result = await sut.TranscribeAsync([1, 2, 3], "en", false, null, CancellationToken.None);
        await sut.LastCleanupTask;
        return result;
    }

    private sealed class StandInHandler(string transcript) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = path.EndsWith("/transcript", StringComparison.Ordinal) ? transcript
                : path == "/v1/files" ? """{"id":"f"}"""
                : """{"id":"t","status":"completed","audio_duration_ms":1000}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }
}
