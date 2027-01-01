using System.Net;
using System.Text.Json;
using TypeWhisper.Plugin.OpenRouter;
using static TypeWhisper.PluginSystem.Tests.ProviderListHandler;

namespace TypeWhisper.PluginSystem.Tests;

/// <summary>Segments make subtitles only when they carry the whole transcript.</summary>
public sealed class OpenRouterCoverageTests
{
    private const string Thai = "สวัสดีครับวันนี้อากาศดีมากเราจะไปเที่ยวทะเลกัน";
    private const string Chinese = "大家早上好欢迎参加今天的会议我们先看预算然后讨论新的计划最后回答问题";

    [Theory]
    [InlineData("Hello there. How are you?", "Hello there.| How are you?")]
    [InlineData("Hello there. How are you?", "hello there|how are you")]
    // Written differently
    [InlineData("It costs five dollars now.", "It costs $5 now.")]
    [InlineData("It costs $5 now.", "It costs five dollars now.")]
    [InlineData("It costs 5 dollars now.", "It costs $5 now.")]
    [InlineData("Up five percent since nineteen eighty four.", "Up 5% since 1984.")]
    [InlineData("One hundred and five of them, or one million dollars.", "105 of them, or $1,000,000.")]
    [InlineData("We meet at twelve fifteen on Monday.", "We meet at 12:15 on Monday.")]
    [InlineData("We drove five kilometers per hour.", "We drove 5 km/h.")]
    [InlineData("Write to example dot com today.", "Write to example.com today.")]
    [InlineData("I don't think it is well-known.", "I dont think it's well known.")]
    [InlineData("I'm going to call them.", "I'm gonna call them.")]
    [InlineData("See you at the café.", "See you at the cafe.")]
    [InlineData("Cafe\u0301 now", "Caf\u00E9 now")]
    [InlineData("一共五百二十三元，谢谢大家。", "一共523元|谢谢大家")]
    [InlineData("I am sure it is ready.", "I'm sure it's ready.")]
    [InlineData("Send an e-mail for 1,250.50 dollars.", "Send an email for $1250.50.")]
    [InlineData("Das kostet fünf Euro und fünfundzwanzig Cent.", "Das kostet 5€ und 25 Cent.")]
    [InlineData("I would say he will not, but they are going to.", "I'd say he won't, but they're gonna.")]
    [InlineData("In nineteen oh five, twenty five people paid 12,345 dollars.", "In 1905, 25 people paid $12345.")]
    [InlineData("Twelve thousand three hundred and forty five.", "12,345.")]
    [InlineData("Call five five five one two.", "Call 55512.")]
    [InlineData("Around 3.5 percent and a hundred more.", "Around three point five percent and 100 more.")]
    [InlineData("一共一百零五元", "一共105元")]
    [InlineData("一百一十", "110")]
    [InlineData("一百十", "110")]
    [InlineData("一千零一十五", "1015")]
    [InlineData("十", "10")]
    [InlineData("We paid five dollars for lunch, got ten percent off, and saved twenty dollars for later.",
        "We paid $5 for lunch, got 10% off, and saved $20 for later.")]
    [InlineData("Rates rose ten per cent, then five per cent in June.", "Rates rose 10%, then 5% in June.")]
    [InlineData("The train leaves at seven oh five.", "The train leaves at 7:05.")]
    [InlineData("Write to page number four at example dot com.", "Write to page #4 @ example.com.")]
    // A unit after a number is a word in every language
    [InlineData("Etwa fünfzig Prozent der Leute.", "Etwa 50 % der Leute.")]
    [InlineData("Etwa 50 Prozent der Leute.", "Etwa 50 % der Leute.")]
    [InlineData("Es kostet 5 Franken und 7 Yen.", "Es kostet 5 ₣ und ¥7.")]
    // Letters joined by dots
    [InlineData("At 3 p.m. in the U.S. or the U.K., e.g. with a Ph.D.", "At 3 PM in the US or the UK, eg with a PhD")]
    [InlineData("At 3 PM in the US or the UK, eg with a PhD.", "At 3 p.m. in the U.S. or the U.K., e.g. with a Ph.D.")]
    // Symbols that nobody says
    [InlineData("♪ La la la ♪ — Hello. • One >> Two", "La la la.|Hello.|One|Two")]
    [InlineData("La la la. Hello. One. Two.", "♪ La la la ♪|— Hello.|• One|>> Two")]
    // One changed word, and sounds only the segments write
    [InlineData("This is not the end of it.", "This is now the end of it.")]
    [InlineData("This is the end of it.", "Um, this is, uh, the end of it.")]
    [InlineData("大家早上好欢迎参加", "大家早上好歡迎参加")]
    [InlineData("...", "...")]
    [InlineData("", "")]
    public void DifferentWriting_IsComplete(string transcript, string segments) =>
        Assert.True(TranscriptCoverage.IsComplete(transcript, segments.Split('|')));

    [Theory]
    [InlineData("Hello there. How are you?", "Hello there.")]
    [InlineData("Hello there. How are you?", "How are you?")]
    [InlineData("Hello there. How are you?", "Hello there.|Hello there.")]
    [InlineData("Hello there. How are you?", "")]
    // Even one word that nothing stands in for
    [InlineData("This is not the end of it.", "This is the end of it.")]
    [InlineData("No no no yes.", "No no yes.")]
    // Missing words next to a number written differently
    [InlineData("It costs five dollars and that is all I can say.", "It costs $5.")]
    [InlineData("It costs 5 dollars and that is all.", "It costs 5")]
    [InlineData("One two three four five six seven eight.", "Something else that nobody ever said here.")]
    [InlineData(Chinese, "大家早上好欢迎参加今天的会议我们先看预算然后讨论新的计划")]
    [InlineData(Chinese, "大家早上好欢迎参加今天的会议|最后回答问题")]
    [InlineData(Thai, "สวัสดีครับวันนี้อากาศดีมาก")]
    [InlineData("今日はとてもいい天気なので散歩に行きます", "今日はとてもいい天気なので")]
    // Missing next to something written differently or added
    [InlineData("I called five friends yesterday.", "I called 5 yesterday.")]
    [InlineData("I called 5 friends yesterday.", "I called five yesterday.")]
    [InlineData("We counted one hundred and five and left.", "We counted 105 left.")]
    [InlineData("We had 25 five year olds.", "We had twenty five year olds.")]
    [InlineData("Rates rose ten per cent, then five in June.", "Rates rose 10%, then 5%.")]
    [InlineData("It is late, we think it does not matter.", "It's late, it's no matter.")]
    [InlineData("We agreed to a 5% increase today.", "We agreed to a 5 increase today.")]
    [InlineData("一共一百五元", "一共105元")]
    [InlineData("There were five, six people in the room.", "There were 5 people in the room.")]
    [InlineData("There were 5, 6 people in the room.", "There were five people in the room.")]
    [InlineData("He paid approximately one hundred dollars to cover repairs last week.", "He paid about $100 for fixing damage last week.")]
    [InlineData("We discussed merging it last week.", "We discussed mergers last week.")]
    [InlineData("Ich rief fünf Freunde an.", "Ich rief 5 an.")]
    [InlineData("I definitely left early today.", "I left, uh, early today.")]
    [InlineData("They did not want that yesterday.", "They now want that yesterday.")]
    [InlineData("一共五百二十三元，谢谢大家。", "一共523，谢谢大家")]
    // Symbols and sentence ends don't stand in for words
    [InlineData("I am here. Not really, she said no.", "I am here.|>> she said no.")]
    [InlineData("Thank you so much. La la la.", "Thank you ♪|♪ La la la.")]
    [InlineData("Hello friend there.", "Hello ´ there.")]
    [InlineData("This is the end really. Then we go.", "This is the end.Then we go.")]
    [InlineData("This is the end. Then we go.", "This is the end.|We go.")]
    [InlineData("We were there and then left.", "We were there & @ # left.")]
    [InlineData("It was 50% or so.", "It was 50%.")]
    [InlineData("At 3 p.m. sharp we go.", "At 3 PM we go.")]
    // A leftover for silence
    [InlineData("", "Thank you.")]
    [InlineData("...", "Thank you.")]
    public void MissingSpeech_IsNotComplete(string transcript, string segments) =>
        Assert.False(TranscriptCoverage.IsComplete(transcript, segments.Split('|')));

    [Fact]
    public void EndOfASentenceWithoutASpace_IsStillTwoWords()
    {
        Assert.True(TranscriptCoverage.IsComplete("This is the end. Then we go.", ["This is the end.Then we go."]));
        Assert.True(TranscriptCoverage.IsComplete("This is the end.Then we go.", ["This is the end.", "Then we go."]));
    }

    [Theory]
    [InlineData("\uFFFE")]
    [InlineData("\uFFFF")]
    [InlineData("\uFDD0")]
    [InlineData("\uD83F\uDFFE")]
    [InlineData("\uD800")]
    [InlineData("\uDC00")]
    [InlineData("\uDC00\uD800")]
    [InlineData("\0")]
    public void InvalidCharacters_AreIgnored(string invalid)
    {
        foreach (var text in (string[])[$"{invalid}Hello {invalid} there{invalid}", $"Hello there {invalid}"])
        {
            Assert.True(TranscriptCoverage.IsComplete(text, ["Hello there"]));
            Assert.True(TranscriptCoverage.IsComplete("Hello there", [text]));
            Assert.False(TranscriptCoverage.IsComplete(text, ["Hello"]));
        }

        Assert.True(TranscriptCoverage.IsComplete(invalid, [invalid]));
    }

    [Theory]
    [InlineData(100, "words")]
    [InlineData(10_000, "words")]
    [InlineData(100, "chinese")]
    [InlineData(20_000, "chinese")]
    [InlineData(20_000, "thai")]
    public void AnyMissingStretch_IsFoundInShortAndHourLongTexts(int length, string language)
    {
        var tokens = language switch
        {
            // Numbers written differently now and then, and words that repeat.
            "words" => Enumerable.Range(0, length).Select(i => i % 50 == 25 ? "five dollars " : i % 3 == 0 ? "the " : $"{Name(i)} ").ToArray(),
            _ => Enumerable.Range(0, length)
                .Select(i => (language == "thai" ? Thai : Chinese) is var source ? source[i * 7 % source.Length].ToString() : "").ToArray(),
        };
        var text = string.Concat(tokens);
        var written = tokens.Select(token => token.Replace("five dollars", "$5")).ToArray();

        Assert.True(TranscriptCoverage.IsComplete(text, Lines(written)));
        foreach (var missing in (int[])[1, 8, length / 20])
        {
            foreach (var start in (int[])[0, length / 2 + 1, length - missing])
            {
                var lacking = written.Where((_, index) => index < start || index >= start + missing).ToArray();
                Assert.False(TranscriptCoverage.IsComplete(text, Lines(lacking)), $"{missing} missing at {start}");
            }
        }

        static IEnumerable<string> Lines(string[] tokens) => tokens.Chunk(12).Select(line => string.Concat(line));
        static string Name(int number) => string.Concat(number.ToString().Select(digit => (char)('a' + digit - '0')));
    }

    [Theory]
    // The last eight of a hundred words, and nothing said at all.
    [InlineData(100, 92, 0)]
    [InlineData(100, 100, 100)]
    [InlineData(0, 3, 0)]
    public async Task Transcription_HasSegmentsOnlyWithTheWholeText(int spoken, int inSegments, int expected)
    {
        var text = string.Join(' ', Enumerable.Range(0, spoken).Select(i => $"w{(char)('a' + i / 26)}{(char)('a' + i % 26)}"));
        var segment = spoken == 0 ? "Thank you." : string.Join(' ', text.Split(' ').Take(inSegments));
        using var client = new HttpClient(new ProviderListHandler(_ =>
            Json(JsonSerializer.Serialize(new { text, segments = new[] { new { text = segment, start = 0, end = 30 } } }), HttpStatusCode.OK)));
        using var sut = new OpenRouterPlugin(client);
        await sut.SetApiKeyAsync("key-a");
        sut.SetFetchedTranscriptionModels([new OpenRouterFetchedModel("some/model", "Some", "0", "0", VerboseJson: true)]);

        var result = await sut.TranscribeAsync([1], null, false, null, CancellationToken.None);

        Assert.Equal(text, result.Text);
        Assert.Equal(expected, result.Segments.Sum(s => s.Text.Split(' ').Length));
    }
}
