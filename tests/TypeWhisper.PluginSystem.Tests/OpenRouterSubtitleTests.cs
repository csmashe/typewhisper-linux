using System.Net;
using System.Text.Json;
using TypeWhisper.Plugin.OpenRouter;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using static TypeWhisper.PluginSystem.Tests.ProviderListHandler;

namespace TypeWhisper.PluginSystem.Tests;

/// <summary>Which times the plugin asks OpenRouter for, and the subtitles it builds from the answer.</summary>
public sealed class OpenRouterSubtitleTests
{
    private const string AudioSetting = "fetchedTranscriptionModels";
    private const string PlainAnswer = """{"text":"Hello there."}""";
    private const string FishModel = "fish-audio/transcribe-2-pro:free";

    [Theory]
    [InlineData("""["word","segment"]""", "segment,word")]
    [InlineData("""["segment"]""", "segment")]
    [InlineData("""["word"]""", "word")]
    [InlineData(null, "")]
    public async Task File_AsksForTheTimesTheListAllows(string? granularities, string expected)
    {
        var server = new StandInServer("some/model", Abilities("""["json","verbose_json"]""", granularities));
        using var sut = await RefreshedAsync(server);

        await TranscribeAsync(sut);

        AssertTimed(Assert.Single(server.Bodies), expected);
    }

    [Fact]
    public async Task File_ModelWithoutTimes_AsksForPlainJson()
    {
        var server = new StandInServer("some/model", Abilities("""["json"]""", null));
        using var sut = await RefreshedAsync(server);

        await TranscribeAsync(sut);

        AssertPlain(Assert.Single(server.Bodies));
    }

    [Theory]
    [InlineData(TranscriptionPurpose.Verbatim)]
    [InlineData(TranscriptionPurpose.Dictation)]
    public async Task Whisper_AlwaysAsksForSegments(TranscriptionPurpose purpose)
    {
        const string whisper = "openai/whisper-large-v3-turbo";
        var server = new StandInServer(whisper, Abilities("""["json","verbose_json"]""", """["word","segment"]""", whisper));
        using var sut = await RefreshedAsync(server);

        await TranscribeAsync(sut, purpose);

        AssertTimed(Assert.Single(server.Bodies), "segment");
    }

    [Theory]
    [InlineData("some/model")]
    [InlineData(FishModel)]
    public async Task Dictation_AsksForPlainJson(string model)
    {
        var server = new StandInServer(model, Abilities("""["json","verbose_json"]""", """["word","segment"]""", model));
        using var sut = await RefreshedAsync(server);

        await TranscribeAsync(sut, TranscriptionPurpose.Dictation);

        AssertPlain(Assert.Single(server.Bodies));
    }

    [Fact]
    public async Task Dictation_DoesNotCheckTimes()
    {
        var server = new StandInServer("some/model", Abilities("""["verbose_json"]""", """["segment"]"""))
        {
            Answer = _ => Json("""{"text":"Hello there.","segments":[{"text":"Hello","start":0,"end":1}]}"""),
        };
        using var sut = await RefreshedAsync(server);

        // A file's incomplete segments are dropped; a dictation's are passed on unread.
        Assert.Empty((await TranscribeAsync(sut)).Segments);
        Assert.Single((await TranscribeAsync(sut, TranscriptionPurpose.Dictation)).Segments);
    }

    [Fact]
    public async Task RefusedTimes_AreAskedForOnceAndTheTextStillArrives()
    {
        var server = new StandInServer("some/model", Abilities("""["verbose_json"]""", """["word"]"""))
        {
            Answer = body => body.TryGetProperty("response_format", out _)
                ? Json("""{"error":{"message":"verbose_json is not supported"}}""", HttpStatusCode.BadRequest)
                : Json(PlainAnswer),
        };
        using var sut = await RefreshedAsync(server);

        var result = await TranscribeAsync(sut);

        Assert.Equal("Hello there.", result.Text);
        Assert.Empty(result.Segments);
        Assert.Equal(2, server.Bodies.Count);
        AssertTimed(server.Bodies[0], "word");
        AssertPlain(server.Bodies[1]);
        Assert.Equal(
            server.Bodies[0].GetProperty("input_audio").GetRawText(),
            server.Bodies[1].GetProperty("input_audio").GetRawText());
    }

    [Theory]
    [InlineData(200, 1)]
    [InlineData(503, 1)]
    [InlineData(413, 1)]
    [InlineData(400, 2)]
    public async Task RefusedTimes_AreNotAskedForAgainForAFewMinutes(int plainStatus, int timedOfTwo)
    {
        var clock = new SteppingClock(new DateTimeOffset(2026, 12, 31, 9, 0, 0, TimeSpan.Zero));
        var server = new StandInServer("some/model", Abilities("[\"verbose_json\"]", "[\"word\"]"))
        {
            Answer = body => body.TryGetProperty("response_format", out _)
                ? Json("{}", HttpStatusCode.BadRequest)
                : Json(PlainAnswer, (HttpStatusCode)plainStatus),
        };
        using var sut = await RefreshedAsync(server, clock);

        _ = await Record.ExceptionAsync(() => TranscribeAsync(sut));
        _ = await Record.ExceptionAsync(() => TranscribeAsync(sut));
        Assert.Equal(timedOfTwo, Timed());
        Assert.Equal(2 + timedOfTwo, server.Bodies.Count);

        clock.Advance(TimeSpan.FromMinutes(5));
        _ = await Record.ExceptionAsync(() => TranscribeAsync(sut));
        Assert.Equal(timedOfTwo + 1, Timed());

        // ReSharper disable once SeparateLocalFunctionsWithJumpStatement -- a trailing `return;` added purely to separate the local function is noise.
        int Timed() => server.Bodies.Count(body => body.TryGetProperty("response_format", out _));
    }

    [Fact]
    public async Task RefusedTimes_AreRememberedPerModel()
    {
        var server = new StandInServer("some/model", Abilities("[\"verbose_json\"]", "[\"word\"]"))
        {
            Answer = body => body.TryGetProperty("response_format", out _) ? Json("{}", HttpStatusCode.BadRequest) : Json(PlainAnswer),
        };
        server.Models = ["some/model", FishModel];
        using var sut = await RefreshedAsync(server);
        await TranscribeAsync(sut);
        server.Bodies.Clear();

        sut.SelectModel(FishModel);
        await TranscribeAsync(sut);

        AssertTimed(server.Bodies[0], "");
    }

    [Fact]
    public async Task Whisper_WordsAreNotRead()
    {
        const string whisper = "openai/whisper-large-v3-turbo";
        var server = new StandInServer(whisper, Abilities("""["json"]""", null))
        {
            Answer = _ => Json("""{"text":"Hello.","words":[{"word":"Hello.","start":0,"end":1}]}"""),
        };
        using var sut = await RefreshedAsync(server);

        var result = await TranscribeAsync(sut);

        Assert.Empty(result.Segments);
        Assert.Empty(result.TokenTimings);
    }

    [Theory]
    [InlineData("openai/whisper-large-v3-turbo", TranscriptionPurpose.Verbatim)]
    [InlineData("openai/whisper-large-v3-turbo", TranscriptionPurpose.Dictation)]
    [InlineData("groq/whisper-large-v3", TranscriptionPurpose.Verbatim)]
    [InlineData("together/whisper-large-v3", TranscriptionPurpose.Verbatim)]
    public async Task RefusedWhisper_FailsAtOnceAndKeepsAskingForTimes(string model, TranscriptionPurpose purpose)
    {
        var server = new StandInServer(model, Abilities("[\"verbose_json\"]", "[\"word\"]", model))
        {
            Answer = _ => Json("{}", HttpStatusCode.BadRequest),
        };
        using var sut = await RefreshedAsync(server);

        for (var request = 1; request <= 2; request++)
        {
            var error = await Assert.ThrowsAsync<PluginRequestException>(() => TranscribeAsync(sut, purpose));
            Assert.Equal(400, error.HttpStatusCode);
            Assert.Equal(request, server.Bodies.Count);
            AssertTimed(server.Bodies[^1], "segment");
        }
    }

    [Theory]
    [InlineData(400, 2)]
    [InlineData(401, 1)]
    [InlineData(402, 1)]
    [InlineData(403, 1)]
    [InlineData(413, 1)]
    [InlineData(422, 1)]
    [InlineData(429, 1)]
    [InlineData(500, 1)]
    [InlineData(503, 1)]
    public async Task OnlyABadRequest_IsSentAgain(int status, int requests)
    {
        var server = new StandInServer("some/model", Abilities("""["verbose_json"]""", null))
        {
            Answer = _ => Json("""{"error":{"message":"no"}}""", (HttpStatusCode)status),
        };
        using var sut = await RefreshedAsync(server);

        var error = await Assert.ThrowsAsync<PluginRequestException>(() => TranscribeAsync(sut));

        Assert.Equal(status, error.HttpStatusCode);
        Assert.Equal(requests, server.Bodies.Count);
    }

    [Fact]
    public async Task BadRequestWithoutTimes_IsNotSentAgain()
    {
        var server = new StandInServer("some/model", Abilities("""["json"]""", null))
        {
            Answer = _ => Json("{}", HttpStatusCode.BadRequest),
        };
        using var sut = await RefreshedAsync(server);

        await Assert.ThrowsAsync<PluginRequestException>(() => TranscribeAsync(sut));

        Assert.Single(server.Bodies);
    }

    [Fact]
    public async Task Words_BecomeCuesInsteadOfOneLongSegment()
    {
        var result = await AnswerAsync("""
            {"text":"Good morning everyone. Welcome back.","duration":"4.5",
             "segments":[{"text":"Good morning everyone. Welcome back.","start":0,"end":60}],
             "words":[{"word":"Good","start":0.07,"end":0.4},{"word":"morning","start":0.4,"end":0.8},
              {"word":"everyone.","start":0.8,"end":1.5},{"word":"Welcome","start":"3","end":"3.5"},
              {"word":"back.","start":3.5,"end":4,"type":"word"}]}
            """);

        Assert.Equal(
            [("Good morning everyone.", 0.07, 1.5), ("Welcome back.", 3, 4)],
            result.Segments.Select(segment => (segment.Text, segment.Start, segment.End)));
        Assert.Equal(5, result.TokenTimings.Count);
        Assert.Equal(4.5, result.DurationSeconds);
    }

    [Fact]
    public async Task AudioEvents_AreNoWords()
    {
        var result = await AnswerAsync("""
            {"text":"Hello there.","words":[{"word":"(music)","start":0,"end":5,"type":"audio_event"},
             {"word":"Hello","start":5,"end":5.5},{"word":"(laughter)","start":5.5,"end":6,"type":"audio_event"},
             {"word":"there.","start":6,"end":6.5}]}
            """);

        Assert.Equal(("Hello there.", 5, 6.5), Assert.Single(result.Segments.Select(s => (s.Text, s.Start, s.End))));
        Assert.Equal(2, result.TokenTimings.Count);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""[null,42,{},{"word":7},{"word":" ","start":0,"end":1}]""")]
    [InlineData("""[{"word":"Hello","start":null,"end":null},{"word":"there."}]""")]
    [InlineData("""[{"word":"Hello","start":0,"end":0},{"word":"there.","start":-1,"end":"x"}]""")]
    [InlineData("""[{"word":"(music)","start":0,"end":5,"type":"audio_event"}]""")]
    public async Task UnusableWords_LeaveTheSegments(string words)
    {
        var withSegment = await AnswerAsync(
            $$"""{"text":"Hello there.","words":{{words}},"segments":[{"text":"Hello there.","start":0,"end":2}]}""");
        var without = await AnswerAsync($$"""{"text":"Hello there.","words":{{words}}}""");

        Assert.Equal(2, Assert.Single(withSegment.Segments).End);
        Assert.Equal("Hello there.", without.Text);
        Assert.Empty(without.Segments);
    }

    [Theory]
    [InlineData("\"duration\":3.5", 3.5)]
    [InlineData("\"duration\":\"3.5\"", 3.5)]
    [InlineData("\"duration\":null,\"usage\":{\"seconds\":\"2.5\"}", 2.5)]
    [InlineData("\"duration\":{},\"usage\":{\"seconds\":2.5}", 2.5)]
    [InlineData("\"duration\":\"NaN\",\"usage\":null", 0)]
    [InlineData("\"duration\":-1", 0)]
    public async Task Duration_IsReadInAnyForm(string json, double expected) =>
        Assert.Equal(expected, (await AnswerAsync($$"""{"text":"Hello",{{json}}}""")).DurationSeconds);

    [Fact]
    public async Task FishAudio_SendsSegmentsThoughTheListLacksIt_WithoutSpeakerMarkers()
    {
        // No granularities: the model documents none.
        var server = new StandInServer(FishModel, Abilities("""["json"]""", null, "other/model"))
        {
            Answer = _ => Json("""
                {"text":"<|speaker:0|> [music] Hello. <|speaker:1|> Hi.",
                 "segments":[{"text":"<|speaker:0|> [music] Hello.","start":0,"end":1},{"text":"<|speaker:1|> Hi.","start":1,"end":2}]}
                """),
        };
        using var sut = await RefreshedAsync(server);

        var result = await TranscribeAsync(sut);

        AssertTimed(Assert.Single(server.Bodies), "");
        Assert.Equal("Hello. Hi.", result.Text);
        Assert.Equal(["Hello.", "Hi."], result.Segments.Select(segment => segment.Text));

        server.Answer = _ => Json("""
            {"text":"<|speaker:0|> Hello.","words":[{"word":"<|speaker:0|>","start":0,"end":0.1},{"word":"Hello.","start":0.1,"end":1}]}
            """);
        Assert.Equal("Hello.", Assert.Single((await TranscribeAsync(sut)).Segments).Text);
    }

    [Theory]
    [InlineData("""
        "words":[{"word":"<|speaker:0|>","start":0,"end":0.1},{"word":"[laughing]","start":0.1,"end":0.5},
         {"word":"Hello","start":0.5,"end":1},{"word":"there.","start":1,"end":2}]
        """, "Hello there.")]
    [InlineData("""
        "segments":[{"text":"<|speaker:0|>","start":0,"end":0.5},{"text":" [laughing] Hello there.","start":0.5,"end":2}]
        """, "Hello there.")]
    [InlineData("""
        "segments":[{"text":"<|speaker:0|> [loud","start":0,"end":0.5},{"text":" noise] Hello there.","start":0.5,"end":2}]
        """, null)]
    // As many letters as the text, which writes the number out.
    [InlineData("""
        "segments":[{"text":"<|speaker:0|> [loud","start":0,"end":0.5},{"text":" noise] 1","start":0.5,"end":2}]
        """, null)]
    // A description split into words can't be told from speech, so there are no subtitles.
    [InlineData("""
        "words":[{"word":"<|speaker:0|>","start":0,"end":0.1},{"word":"[loud","start":0.1,"end":0.2},{"word":"noise]","start":0.2,"end":0.5},
         {"word":"Hello","start":0.5,"end":1},{"word":"there.","start":1,"end":2}]
        """, null)]
    public async Task FishAudio_SubtitlesShowNoSoundTheTextLeavesOut(string times, string? expected)
    {
        var server = new StandInServer(FishModel, Abilities("""["json"]""", null, "other/model"))
        {
            Answer = _ => Json($$"""{"text":"<|speaker:0|> [loud noise] Hello there.",{{times}}}"""),
        };
        using var sut = await RefreshedAsync(server);

        var result = await TranscribeAsync(sut);

        Assert.Equal("Hello there.", result.Text);
        Assert.Equal(expected is null ? [] : [expected], result.Segments.Select(segment => segment.Text));
    }

    [Theory]
    [InlineData("""
        "words":[{"word":"<|speaker:0|>","start":0,"end":0.1},{"word":"[loud","start":0.1,"end":0.2},{"word":"noise]","start":0.2,"end":0.5}]
        """, null)]
    [InlineData("""
        "words":[{"word":"<|speaker:0|> [loud","start":0,"end":0.2},{"word":"noise]","start":0.2,"end":0.5}]
        """, null)]
    [InlineData("""
        "words":[{"word":"<|speaker:0|>","start":0,"end":0.1},{"word":"[loud","start":0.1,"end":0.2,"type":"audio_event"},
         {"word":"noise]","start":0.2,"end":0.5,"type":"audio_event"},{"word":"Loud","start":1,"end":1.5},{"word":"noise.","start":1.5,"end":2}]
        """, 1.0)]
    public async Task FishAudio_SplitSoundWithTheSpokenWords_IsNotMistakenForThem(string times, double? expectedStart)
    {
        var server = new StandInServer(FishModel, Abilities("""["json"]""", null, "other/model"))
        {
            Answer = _ => Json($$"""{"text":"<|speaker:0|> [loud noise] Loud noise.",{{times}}}"""),
        };
        using var sut = await RefreshedAsync(server);

        var result = await TranscribeAsync(sut);

        Assert.Equal("Loud noise.", result.Text);
        Assert.Equal(expectedStart is { } start ? [start] : [], result.Segments.Select(segment => segment.Start));
    }

    [Fact]
    public async Task SoundInTheText_IsNotMistakenForTheWordAfterIt()
    {
        var result = await AnswerAsync("""
            {"text":"(music) music stops","words":[{"word":"(music)","start":0,"end":1,"type":"audio_event"},
             {"word":"music","start":1,"end":2},{"word":"stops","start":5,"end":6}]}
            """);

        Assert.Equal(["(music) music", "stops"], result.Segments.Select(segment => segment.Text));
    }

    [Fact]
    public async Task UnreadableAnswerAfterRefusedTimes_IsRememberedToo()
    {
        var server = new StandInServer("some/model", Abilities("""["verbose_json"]""", """["word"]"""))
        {
            Answer = body => body.TryGetProperty("response_format", out _) ? Json("{}", HttpStatusCode.BadRequest) : Json("oops"),
        };
        using var sut = await RefreshedAsync(server);

        await Assert.ThrowsAnyAsync<JsonException>(() => TranscribeAsync(sut));
        await Assert.ThrowsAnyAsync<JsonException>(() => TranscribeAsync(sut));

        Assert.Equal(3, server.Bodies.Count);
        AssertPlain(server.Bodies[2]);
    }

    private const string TwoSentences = "I paid $5 for it. Then we went home and slept.";

    // Each entry is word|start|end; "-" is a missing time.
    [Theory]
    [InlineData("I|0|0.5 paid|0.5|1 five|1|1.3")]
    [InlineData("I|0|0.5 paid|0.5|1 $5|1|1.3")]
    [InlineData("I|0|0.2 paid|0.2|0.4 five|0.4|0.5 dollars|0.5|0.6 for|0.6|0.8 it.|0.8|1 Then|3|3.2 we|3.2|3.4 went|3.4|3.6 home|3.6|3.8 and|3.8|4 slept.|4|5")]
    [InlineData("I|0|0.5 paid|-|- $5|-|- for|-|- it.|-|- Then|-|- we|-|- went|-|- home|-|- and|-|- slept.|-|-")]
    [InlineData("I|0|0.2 paid|30|31 $5|0.4|0.6 for|0.6|0.8 it.|0.8|1 Then|3|3.2 we|3.2|3.4 went|3.4|3.6 home|3.6|3.8 and|3.8|4 slept.|4|5")]
    [InlineData("I|0|0.2 paid|0.2|0.4 $5|0.4|0.6 for|0.6|0.8 it.|0.8|1 Then|3|3.2 we|3.2|3.4 went|3.4|3.6 home|3.6|3.8 and|3.8|4 slept.|900|901")]
    [InlineData("I|0|0.2 paid|0.2|0.4 $5|0.4|0.6 for|0.6|0.8 it.|0.8|1 Then|3|3.2 we|3.2|3.4 went|-|- home|-|- and|-|- slept.|-|-")]
    public async Task WordsThatDoNotFitTheText_LeaveTheSegmentsOrNoTimes(string words)
    {
        var json = string.Join(',', words.Split(' ').Select(entry => entry.Split('|')).Select(word =>
            $$"""{"word":"{{word[0]}}"{{(word[1] == "-" ? "" : $""","start":{word[1]},"end":{word[2]}""")}}}"""));
        const string segments = """{"text":"I paid $5 for it.","start":0,"end":3},{"text":"Then we went home and slept.","start":3,"end":6}""";

        var withSegments = await AnswerAsync($$"""{"text":"{{TwoSentences}}","duration":6,"words":[{{json}}],"segments":[{{segments}}]}""");
        var without = await AnswerAsync($$"""{"text":"{{TwoSentences}}","duration":6,"words":[{{json}}]}""");

        Assert.Equal(["I paid $5 for it.", "Then we went home and slept."], withSegments.Segments.Select(segment => segment.Text));
        Assert.Empty(withSegments.TokenTimings);
        Assert.Equal(TwoSentences, without.Text);
        Assert.Empty(without.Segments);
        Assert.Empty(without.TokenTimings);
    }

    [Theory]
    [InlineData("\"duration\":6", 30, false)]
    [InlineData("\"usage\":{\"seconds\":6}", 30, false)]
    [InlineData("\"duration\":0,\"usage\":{\"seconds\":6}", 30, false)]
    // Without a duration, the segments tell the length.
    [InlineData("\"language\":\"en\"", 30, true)]
    [InlineData("\"duration\":0", 90, false)]
    public async Task SegmentThatEndsTooLate_DoesNotLetWordsEndAfterTheRecording(string json, int start, bool usesWords)
    {
        var result = await AnswerAsync($$"""
            {"text":"Hello there.",{{json}},"segments":[{"text":"Hello there.","start":0,"end":60}],
             "words":[{"word":"Hello","start":{{start}},"end":{{start}}.5},{"word":"there.","start":{{start}}.5,"end":{{start + 1}}}]}
            """);

        Assert.Equal(usesWords ? start + 1 : 60, Assert.Single(result.Segments).End);
        Assert.Equal(usesWords, result.TokenTimings.Count > 0);
    }

    [Theory]
    // A second segment without a usable time, a missing second segment, and no length at all.
    [InlineData("""{"text":"Hello there.","start":0,"end":1},{"text":"How are you?","start":null,"end":2}""")]
    [InlineData("""{"text":"Hello there.","start":0,"end":1}""")]
    [InlineData("""{"text":"Hello there. How are you?","start":0,"end":0}""")]
    [InlineData("""{"text":"Hello there.","start":0,"end":1},{"text":"How are you?","start":1,"end":1}""")]
    public async Task IncompleteSegments_GiveTheTextWithoutTimes(string segments)
    {
        var result = await AnswerAsync($$"""{"text":"Hello there. How are you?","segments":[{{segments}}]}""");

        Assert.Equal("Hello there. How are you?", result.Text);
        Assert.Empty(result.Segments);
    }

    [Theory]
    [InlineData("大家早上好，欢迎。", "大家|0|0.5 早上|0.5|1 好|1|1.3 欢迎|1.5|2")]
    [InlineData("おはようございます。今日は「天気」がいいですね！",
        "おはよう|0|0.5 ございます|0.5|1 。|1|1 今日|2|2.3 は|2.3|2.4 天気|2.5|3 が|3|3.1 いい|3.1|3.4 です|3.4|3.7 ね|3.7|4")]
    [InlineData("Yes, it's 3.5 €. (Laughter) Fine!", "Yes|0|0.2 it's|0.2|0.4 3.5|0.4|0.8 €|0.8|1 Fine|2|3", "(Laughter)")]
    // The transcript's own spelling is shown, whatever case and signs the words have.
    [InlineData("I paid 5€. Don't tell Mr. O'Neil!", "i|0|0.2 paid|0.2|0.4 5|0.4|0.6 dont|0.6|0.8 tell|0.8|1 mr|1|1.2 oneil|1.2|1.4")]
    [InlineData("वह घर गया। फिर सो गया।", "वह|0|0.5 घर|0.5|1 गया|1|1.5 फिर|1.5|2 सो|2|2.5 गया|2.5|3")]
    [InlineData("Good morning 😊", "Good|0|0.5 morning|0.5|1")]
    [InlineData("Good morning \u2600\uFE0F", "Good|0|0.5 morning|0.5|1")]
    [InlineData("吉𠮷さん、𠮷田です", "吉|0|0.3 𠮷さん|0.3|1 𠮷田|1|1.5 です|1.5|2")]
    // A mark with a wrong time of its own makes no cue.
    [InlineData("One two!", "One|0|0.5 two|0.5|1 !|900|901")]
    // One word without a usable time joins its neighbours, and a small step back is overlapping speech.
    [InlineData("One two three four five", "One|0|0.5 two|1|0.5 three|1|1.5 four|1.5|2 five|2|3")]
    [InlineData("One two three four five", "One|0|0.5 two|0.5|1 three|1|1.5 four|0.9|1.4 five|2|3")]
    public async Task WordsWithoutPunctuationOrWithASmallFlaw_StillMakeCues(string text, string words, string? soundInText = null)
    {
        var entries = words.Split(' ').Select(entry => entry.Split('|'))
            .Select(word => $$"""{"word":"{{word[0]}}","start":{{word[1]}},"end":{{word[2]}}}""").ToList();
        if (soundInText is not null)
            entries.Insert(entries.Count - 1, $$"""{"word":"{{soundInText}}","start":1,"end":2,"type":"audio_event"}""");

        var result = await AnswerAsync(
            $$"""{"text":"{{text}}","words":[{{string.Join(',', entries)}}],"segments":[{"text":"{{text}}","start":0,"end":60}]}""");

        Assert.DoesNotContain(result.Segments, segment => segment.End > 4);
        Assert.Equal(text.Replace(" ", ""), string.Concat(result.Segments.Select(segment => segment.Text)).Replace(" ", ""));
    }

    [Fact]
    public async Task ModelsSavedByAnOlderVersion_StillTranscribeAndLearnTheirTimesOnRefresh()
    {
        var host = NewHost("some/model");
        host.SetSetting(AudioSetting, JsonDocument.Parse(
            """[{"Id":"some/model","Name":"Some","PromptPrice":"0","CompletionPrice":"0"}]""").RootElement);
        var server = new StandInServer("some/model", Abilities("""["verbose_json"]""", """["segment"]"""));
        using (var sut = new OpenRouterPlugin(new HttpClient(server)))
        {
            await sut.ActivateAsync(host);
            Assert.Equal("Hello there.", (await TranscribeAsync(sut)).Text);
            AssertPlain(server.Bodies[0]);
            await sut.RefreshModelCatalogAsync();
        }

        // The abilities are saved, so a restart keeps them.
        using var restarted = new OpenRouterPlugin(new HttpClient(server));
        await restarted.ActivateAsync(host);
        await TranscribeAsync(restarted);
        AssertTimed(server.Bodies[1], "segment");
    }

    [Theory]
    [InlineData("""{"data":[]}""", HttpStatusCode.OK)]
    [InlineData("""{"data":[{"id":"some/model","output_modalities":["transcription"]}]}""", HttpStatusCode.OK)]
    [InlineData("oops", HttpStatusCode.OK)]
    [InlineData("", HttpStatusCode.ServiceUnavailable)]
    public async Task FailedAbilitiesList_KeepsTheKnownTimesAndTheNewModels(string body, HttpStatusCode status)
    {
        var server = new StandInServer("some/model", Abilities("""["verbose_json"]""", """["word"]"""));
        using var sut = await RefreshedAsync(server);
        server.Abilities = () => Json(body, status);
        server.Models = ["some/model", "new/model"];

        await sut.RefreshModelCatalogAsync();
        await TranscribeAsync(sut);

        Assert.Equal(["new/model", "some/model"], sut.TranscriptionModels.Select(model => model.Id));
        AssertTimed(Assert.Single(server.Bodies), "word");
    }

    [Theory]
    [InlineData("""{"data":[null,{"id":null},{"id":""}]}""")]
    [InlineData("""{"data":[{"id":"some/model"}]}""")]
    [InlineData("""{"data":[{"id":"some/model","output_modalities":[{"type":"transcription"}]}]}""")]
    [InlineData("""{"data":[{"id":"some/model","output_modalities":[{"type":"transcription","supported_parameters":{}}]}]}""")]
    [InlineData("""{"data":[{"id":"some/model","output_modalities":[{"type":"transcription","supported_parameters":{"response_format":{"values":[null]}}}]}]}""")]
    [InlineData("""{"data":[{"id":"some/model","output_modalities":[{"type":"transcription","supported_parameters":{"response_format":{"values":["verbose_json"]},"timestamp_granularities":{"items":{"values":[null]}}}}]}]}""")]
    [InlineData(null)]
    public async Task ModelWithoutAUsableEntry_KeepsItsKnownTimesAlsoAfterARestart(string? list)
    {
        var host = NewHost("some/model");
        var server = new StandInServer("some/model", Abilities("[\"verbose_json\"]", "[\"word\"]"));
        using (var sut = new OpenRouterPlugin(new HttpClient(server)))
        {
            await sut.ActivateAsync(host);
            await sut.RefreshModelCatalogAsync();
            server.Models = ["some/model", "other/model"];
            server.Abilities = () => Json(list ?? Abilities("[\"verbose_json\"]", "[\"segment\"]", "other/model"));
            await sut.RefreshModelCatalogAsync();
            await TranscribeAsync(sut);
        }

        using var restarted = new OpenRouterPlugin(new HttpClient(server));
        await restarted.ActivateAsync(host);
        await TranscribeAsync(restarted);

        Assert.Equal(2, server.Bodies.Count);
        Assert.All(server.Bodies, body => AssertTimed(body, "word"));
        Assert.Equal(list is null, restarted.FetchedTranscriptionModels.Single(model => model.Id == "other/model").SegmentTimes);
    }

    [Fact]
    public async Task ModelThatStopsOfferingTimes_IsAskedForPlainJson()
    {
        var server = new StandInServer("some/model", Abilities("[\"verbose_json\"]", "[\"word\"]"));
        using var sut = await RefreshedAsync(server);
        server.Abilities = () => Json(Abilities("[\"json\"]", null));

        await sut.RefreshModelCatalogAsync();
        await TranscribeAsync(sut);

        AssertPlain(Assert.Single(server.Bodies));
    }

    [Fact]
    public async Task StalledAbilitiesList_DoesNotCostTheModelList()
    {
        var server = new StandInServer("some/model", "")
        {
            AbilitiesDelay = Timeout.InfiniteTimeSpan,
            // With the abilities' own 1 s after it, the list would miss the deadline.
            ModelsDelay = TimeSpan.FromSeconds(3.2),
        };
        using var sut = new OpenRouterPlugin(new HttpClient(server), TimeSpan.FromSeconds(4));
        await sut.ActivateAsync(NewHost("some/model"));

        await sut.RefreshModelCatalogAsync();

        Assert.Equal("some/model", Assert.Single(sut.TranscriptionModels).Id);
    }

    private static async Task<PluginTranscriptionResult> AnswerAsync(string json)
    {
        var server = new StandInServer("some/model", Abilities("""["verbose_json"]""", """["word","segment"]"""))
        {
            Answer = _ => Json(json),
        };
        using var sut = await RefreshedAsync(server);
        return await TranscribeAsync(sut);
    }

    private static string Abilities(string formats, string? granularities, string model = "some/model")
    {
        var times = granularities is null
            ? ""
            : $$$""","timestamp_granularities":{"type":"array","items":{"type":"enum","values":{{{granularities}}}}}""";
        return $$$"""
            {"data":[{"id":"{{{model}}}","output_modalities":[{"type":"transcription","supported_parameters":
             {"response_format":{"type":"enum","values":{{{formats}}}}{{{times}}}}}]}]}
            """;
    }

    private static RefreshTestHost NewHost(string model)
    {
        var host = new RefreshTestHost { Secrets = { ["api-key"] = "key-a" } };
        host.SetSetting("selectedTranscriptionModel", model);
        return host;
    }

    private static async Task<OpenRouterPlugin> RefreshedAsync(StandInServer server, TimeProvider? clock = null)
    {
        var sut = new OpenRouterPlugin(new HttpClient(server), clock: clock);
        await sut.ActivateAsync(NewHost(server.Models[0]));
        await sut.RefreshModelCatalogAsync();
        return sut;
    }

    private static async Task<PluginTranscriptionResult> TranscribeAsync(
        OpenRouterPlugin sut, TranscriptionPurpose purpose = TranscriptionPurpose.Verbatim)
    {
        using var scope = TranscriptionRequestContext.Begin(purpose);
        return await sut.TranscribeAsync([1, 2], null, false, null, CancellationToken.None);
    }

    private static void AssertTimed(JsonElement body, string granularities)
    {
        Assert.Equal("verbose_json", body.GetProperty("response_format").GetString());
        Assert.Equal(granularities.Length > 0, body.TryGetProperty("timestamp_granularities", out var sent));
        if (granularities.Length > 0)
            Assert.Equal(granularities, string.Join(',', sent.EnumerateArray().Select(item => item.GetString())));
    }

    private static void AssertPlain(JsonElement body)
    {
        Assert.False(body.TryGetProperty("response_format", out _));
        Assert.False(body.TryGetProperty("timestamp_granularities", out _));
    }

    private sealed class StandInServer(string model, string abilities) : HttpMessageHandler
    {
        public string[] Models { get; set; } = [model];
        // ReSharper disable once MemberHidesStaticFromOuterClass -- the answer that the outer method writes, always read through a server.
        public Func<HttpResponseMessage> Abilities { get; set; } = () => Json(abilities);
        public TimeSpan AbilitiesDelay { get; init; }
        public TimeSpan ModelsDelay { get; init; }
        public Func<JsonElement, HttpResponseMessage> Answer { get; set; } = _ => Json(PlainAnswer);
        public List<JsonElement> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/api/v1/models":
                    await Task.Delay(ModelsDelay, cancellationToken);
                    return ProviderListHandler.Models(Models);
                case "/api/v1/audio/transcriptions/models":
                    await Task.Delay(AbilitiesDelay, cancellationToken);
                    return Abilities();
                default:
                    Assert.Equal("/api/v1/audio/transcriptions", request.RequestUri.AbsolutePath);
                    using (var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)))
                        Bodies.Add(body.RootElement.Clone());
                    return Answer(Bodies[^1]);
            }
        }
    }
}
