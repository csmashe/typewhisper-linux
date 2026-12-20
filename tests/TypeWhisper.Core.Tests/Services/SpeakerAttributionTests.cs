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
