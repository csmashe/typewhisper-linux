using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;

namespace TypeWhisper.Core.Tests.Services;

public sealed class SpeakerAttributionTests
{
    private static string Label(int number) => $"Speaker {number}";

    [Fact]
    public void Label_TakesTheVoiceThatOverlapsTheSegmentLongest()
    {
        TranscriptionSegment[] segments = [new("a", 0, 4), new("b", 4, 6), new("only S2", 2, 3), new("only S1", 5, 6)];
        SpeakerTurn[] turns = [new("S1", 0, 1.5), new("S2", 1.5, 4.5), new("S1", 4.5, 6)];

        var labelled = SpeakerAttribution.Label(segments, turns, Label);

        // "a" belongs to S2 (2.5 s against 1.5 s), "b" to S1 (1.5 s against 0.5 s).
        Assert.Equal(["Speaker 1", "Speaker 2", "Speaker 1", "Speaker 2"], labelled.Select(segment => segment.Speaker));
    }

    [Fact]
    public void Label_NumbersVoicesByTheirFirstSegmentAndSkipsUnheardOnes()
    {
        TranscriptionSegment[] segments = [new("later", 5, 6), new("first", 1, 2)];
        SpeakerTurn[] turns = [new("S9", 0, 0.5), new("S2", 1, 2), new("S5", 5, 6)];

        var labelled = SpeakerAttribution.Label(segments, turns, Label);

        // S9 speaks first but under no segment, so S2 is Speaker 1.
        Assert.Equal(["Speaker 2", "Speaker 1"], labelled.Select(segment => segment.Speaker));
        Assert.Equal(["later", "first"], labelled.Select(segment => segment.Text));
    }

    [Fact]
    public void Label_ASegmentNoTurnCoversGoesToTheNearestVoice()
    {
        TranscriptionSegment[] segments = [new("a", 0, 1), new("gap", 3, 3.5), new("b", 5, 6)];
        SpeakerTurn[] turns = [new("S1", 0, 1), new("S2", 3.8, 6)];

        var labelled = SpeakerAttribution.Label(segments, turns, Label);

        Assert.Equal(["Speaker 1", "Speaker 2", "Speaker 2"], labelled.Select(segment => segment.Speaker));
    }

    [Fact]
    public void Label_SkipMixed_LeavesOnlySegmentsOfSeveralVoicesUnlabelled()
    {
        TranscriptionSegment[] segments = [new("mixed", 0, 4), new("a", 4, 6), new("b", 6, 8)];
        SpeakerTurn[] turns = [new("S1", 0, 2), new("S2", 2, 6), new("S1", 6, 8)];

        var labelled = SpeakerAttribution.Label(segments, turns, Label, skipMixed: true);

        // Numbers follow the labelled segments, so the transcript starts with Speaker 1.
        Assert.Equal([null, "Speaker 1", "Speaker 2"], labelled.Select(segment => segment.Speaker));
    }

    [Fact]
    public void Label_BlankSegmentsTakeNoNumber()
    {
        TranscriptionSegment[] segments = [new(" ", 0, 1), new("a", 1, 2), new("b", 2, 3), new("", 3, 4)];
        SpeakerTurn[] turns = [new("S1", 0, 1), new("S2", 1, 2), new("S3", 2, 4)];

        var labelled = SpeakerAttribution.Label(segments, turns, Label);

        Assert.Equal([null, "Speaker 1", "Speaker 2", "Speaker 2"], labelled.Select(segment => segment.Speaker));
    }

    [Fact]
    public void Label_WithoutTurnsReturnsTheSegmentsUnchanged()
    {
        TranscriptionSegment[] segments = [new("a", 0, 1)];

        Assert.Same(segments, SpeakerAttribution.Label(segments, [new SpeakerTurn("S1", 2, 2)], Label));
    }

    [Fact]
    public void Paragraphs_JoinConsecutiveSegmentsOfOneSpeakerInTimeOrder()
    {
        TranscriptionSegment[] segments =
        [
            new(" two", 1, 2) { Speaker = "Speaker 1" },
            new(" one", 0, 1) { Speaker = "Speaker 1" },
            new(" ", 2, 2.5) { Speaker = "Speaker 2" },
            new(" three", 3, 4) { Speaker = "Speaker 2" },
            new("four", 4, 5) { Speaker = "Speaker 1" },
        ];

        Assert.Equal(
            [new SpeakerParagraph("Speaker 1", "one two"), new SpeakerParagraph("Speaker 2", "three"), new SpeakerParagraph("Speaker 1", "four")],
            SpeakerAttribution.Paragraphs(segments)
        );
    }

    [Fact]
    public void Paragraphs_JoinChineseAndJapanesePiecesWithoutSpaces()
    {
        TranscriptionSegment[] segments =
        [
            new("你好。", 0, 1) { Speaker = "Speaker 1" },
            new("我很好", 1, 2) { Speaker = "Speaker 1" },
            new("OK", 2, 3) { Speaker = "Speaker 1" },
            new("fine", 3, 4) { Speaker = "Speaker 1" },
        ];

        Assert.Equal([new SpeakerParagraph("Speaker 1", "你好。我很好OK fine")], SpeakerAttribution.Paragraphs(segments));
    }

    [Fact]
    public void Words_JoinSubwordTokensAtWordStarts()
    {
        TranscriptionSegment[] tokens =
        [
            new("\u2581Type", 0, 0.2), new("Whis", 0.2, 0.4), new("per", 0.4, 0.5), new(" is", 0.6, 0.7), new("\u2581", 0.7, 0.7), new("\u2581fast.", 0.8, 1),
        ];

        var words = SpeakerAttribution.Words(tokens);

        Assert.Equal(
            [("TypeWhisper", 0.0, 0.5), ("is", 0.6, 0.7), ("fast.", 0.8, 1.0)],
            words.Select(word => (word.Text, word.Start, word.End))
        );
    }

    [Fact]
    public void Words_StartAWordAfterAStandaloneBoundaryToken()
    {
        TranscriptionSegment[] tokens = [new("\u2581Hello", 0, 0.5), new("\u2581", 0.8, 0.8), new("world", 1, 1.5)];

        var words = SpeakerAttribution.Words(tokens);

        Assert.Equal(
            [("Hello", 0.0, 0.5), ("world", 1.0, 1.5)],
            words.Select(word => (word.Text, word.Start, word.End))
        );
    }

    [Fact]
    public void Words_KeepChineseAndJapaneseTokensApart()
    {
        TranscriptionSegment[] tokens = [new("\u2581你", 0, 0.5), new("好", 0.5, 1), new("。", 1, 1.2), new("はい", 3, 3.5)];

        var words = SpeakerAttribution.Words(tokens);

        Assert.Equal(["你", "好。", "はい"], words.Select(word => word.Text));
    }

    [Fact]
    public void Words_StartAWordAtAChineseTokenAfterLatinText()
    {
        TranscriptionSegment[] tokens = [new("\u2581O", 0, 0.2), new("K", 0.2, 0.5), new("你", 0.5, 1), new("好", 1, 1.5), new("。", 1.5, 1.6)];

        var words = SpeakerAttribution.Words(tokens);

        Assert.Equal(["OK", "你", "好。"], words.Select(word => word.Text));
    }

    [Fact]
    public void SplitBySpeaker_CutsOnlySegmentsWhereTheSpeakerChanges()
    {
        TranscriptionSegment[] segments = [new("Hello there. Hi you.", 0, 10), new("Fine.", 10, 20)];
        TranscriptionSegment[] words =
        [
            new("Hello", 1, 2) { Speaker = "A" },
            new("there.", 2, 3) { Speaker = "A" },
            new("Hi", 6, 7) { Speaker = "B" },
            new("you.", 7, 8) { Speaker = "B" },
            new("Fine.", 12, 13) { Speaker = "B" },
        ];

        Assert.Equal(
            [
                new TranscriptionSegment("Hello there.", 0, 3) { Speaker = "A" },
                new TranscriptionSegment("Hi you.", 6, 10) { Speaker = "B" },
                new TranscriptionSegment("Fine.", 10, 20) { Speaker = "B" },
            ],
            SpeakerAttribution.SplitBySpeaker(segments, words)
        );
    }

    [Fact]
    public void SplitBySpeaker_EndsAPieceBeforeTheNextSpeakerStarts()
    {
        // "there." and "Hi" come from the same audio frame.
        TranscriptionSegment[] words =
        [
            new("Hello", 1, 1.04) { Speaker = "A" },
            new("there.", 2, 2.04) { Speaker = "A" },
            new("Hi", 2, 2.04) { Speaker = "B" },
        ];

        var pieces = SpeakerAttribution.SplitBySpeaker([new TranscriptionSegment("Hello there. Hi", 0, 3)], words);

        Assert.Equal([(0.0, 2.0), (2.0, 3.0)], pieces!.Select(piece => (piece.Start, piece.End)));
    }

    [Fact]
    public void SplitBySpeaker_KeepsTheTimeOfAWordThatStartsWithTheNextSpeaker()
    {
        TranscriptionSegment[] words =
        [
            new("Hello", 1, 1.04) { Speaker = "A" },
            new("Hi", 2, 2.04) { Speaker = "B" },
            new("there.", 2, 2.4) { Speaker = "A" },
        ];

        var pieces = SpeakerAttribution.SplitBySpeaker([new TranscriptionSegment("Hello Hi there.", 0, 3)], words);

        Assert.Equal([(0.0, 1.04), (2.0, 2.04), (2.0, 3.0)], pieces!.Select(piece => (piece.Start, piece.End)));
    }

    [Fact]
    public void SplitBySpeaker_ReturnsNullWhenTheWordsDoNotSpellTheSegments()
    {
        TranscriptionSegment[] segments = [new("Hello there.", 0, 2)];

        Assert.Null(SpeakerAttribution.SplitBySpeaker(segments, []));
        Assert.Null(SpeakerAttribution.SplitBySpeaker(segments, [new TranscriptionSegment("Hello", 0, 1)]));
        Assert.Null(SpeakerAttribution.SplitBySpeaker(segments, [new TranscriptionSegment("Hello", 0, 1), new TranscriptionSegment("you.", 1, 2)]));
        Assert.Null(SpeakerAttribution.SplitBySpeaker(segments, [new TranscriptionSegment("Hello", 0, 1), new TranscriptionSegment("there.", 1, 2), new TranscriptionSegment("Hi", 2, 3)]));
    }

    [Theory]
    [InlineData(5, 5.9, false)] // a short interjection
    [InlineData(5, 6, true)]
    [InlineData(9.2, 14, false)] // the next turn starting just before the segment ends
    public void HoldsSecondVoice_NeedsASecondOfAnotherVoice(double start, double end, bool expected) =>
        Assert.Equal(
            expected,
            SpeakerAttribution.HoldsSecondVoice(new TranscriptionSegment("a", 0, 10), [new SpeakerTurn("S1", 0, 10), new SpeakerTurn("S2", start, end)])
        );

    [Fact]
    public void HoldsSecondVoice_AddsUpEveryOtherVoice() =>
        Assert.True(
            SpeakerAttribution.HoldsSecondVoice(
                new TranscriptionSegment("a", 0, 10),
                [new SpeakerTurn("S1", 0, 8), new SpeakerTurn("S2", 8, 8.6), new SpeakerTurn("S3", 9, 9.6)]
            )
        );

    [Fact]
    public void Covers_IgnoresOnlyWhitespace()
    {
        TranscriptionSegment[] timed = [new(" Hello there.", 0, 1), new("Hi!", 1, 2)];

        Assert.True(SpeakerAttribution.Covers(timed, "Hello  there. Hi!"));
        Assert.False(SpeakerAttribution.Covers(timed, "Hello there. Hi, how are you?"));
        Assert.False(SpeakerAttribution.Covers([new TranscriptionSegment("hello there", 0, 1), new TranscriptionSegment("hi", 1, 2)], "Hello there. Hi!"));
    }

    [Fact]
    public void Replace_MovesReplacementsOntoTheWordsTheyCover()
    {
        TranscriptionSegment[] words = [new("Ask", 0, 0.5), new("type", 0.6, 0.8), new("whisper", 0.8, 1.2), new("now.", 1.5, 2)];

        var replaced = SpeakerAttribution.Replace(words, "Ask type whisper now.", [(4, 12, "TypeWhisper"), (17, 3, "NOW")]);

        Assert.Equal(
            [("Ask", 0.0, 0.5), ("TypeWhisper", 0.6, 1.2), ("NOW.", 1.5, 2.0)],
            replaced!.Select(word => (word.Text, word.Start, word.End))
        );
        Assert.Null(SpeakerAttribution.Replace(words, "something else", []));
        // Words that differ from the transcript only in case still take the replacement and the transcript's spelling.
        Assert.Equal(
            ["ASK", "TypeWhisper", "now."],
            SpeakerAttribution.Replace(words, "ASK type whisper now.", [(4, 12, "TypeWhisper")])!.Select(word => word.Text)
        );
    }

    [Fact]
    public void Replace_AcrossASpeakerChange_KeepsTheFirstSpeaker()
    {
        TranscriptionSegment[] words =
        [
            new("type", 0.6, 0.8) { Speaker = "Speaker 1" },
            new("whisper", 0.8, 1.2) { Speaker = "Speaker 2" },
        ];

        var replaced = SpeakerAttribution.Replace(words, "type whisper", [(0, 12, "TypeWhisper")]);

        Assert.Equal([("TypeWhisper", 0.6, 1.2, "Speaker 1")], replaced!.Select(word => (word.Text, word.Start, word.End, word.Speaker)));
    }

    [Fact]
    public void Replace_TakingASpeakersOnlyWords_RenumbersTheSpeakersLeft()
    {
        TranscriptionSegment[] words =
        [
            new("type", 0.6, 0.8) { Speaker = "Speaker 1" },
            new("whisper", 0.8, 1.2) { Speaker = "Speaker 2" },
            new("now.", 1.5, 2) { Speaker = "Speaker 3" },
        ];

        var replaced = SpeakerAttribution.Replace(words, "type whisper now.", [(0, 12, "TypeWhisper")]);

        Assert.Equal([("TypeWhisper", "Speaker 1"), ("now.", "Speaker 2")], replaced!.Select(word => (word.Text, word.Speaker)));
    }
}
