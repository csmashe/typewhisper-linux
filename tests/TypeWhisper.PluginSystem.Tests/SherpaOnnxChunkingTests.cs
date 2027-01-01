extern alias SherpaOnnx;

using SherpaOnnx::TypeWhisper.Plugin.SherpaOnnx;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class SherpaOnnxChunkingTests
{
    private const int SampleRate = SherpaDecodeCoordinator.SampleRate;

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(15, false)]
    [InlineData(16, false)]
    [InlineData(16, true)]
    [InlineData(29, false)]
    [InlineData(61, false)]
    [InlineData(61, true)]
    [InlineData(300, false)]
    public void PlanChunks_OwnedRangesCoverEverySampleWithinTheMaximum(
        int seconds,
        bool canary
    )
    {
        var audio = Speech(seconds * SampleRate + 123);

        var chunks = SherpaDecodeCoordinator.PlanChunks(audio, canary);

        Assert.Equal(0, chunks[0].OwnedStart);
        Assert.Equal(audio.Length, chunks[^1].OwnedEnd);
        for (var i = 0; i < chunks.Count; i++)
        {
            var chunk = chunks[i];
            Assert.InRange(chunk.End - chunk.Start, 1, SherpaDecodeCoordinator.MaximumChunkSampleCount);
            Assert.True(chunk.OwnedStart < chunk.OwnedEnd);
            Assert.InRange(chunk.OwnedStart, chunk.Start, chunk.End);
            Assert.InRange(chunk.OwnedEnd, chunk.Start, chunk.End);
            if (i > 0)
                Assert.Equal(chunks[i - 1].OwnedEnd, chunk.OwnedStart);

            var context = canary || chunks.Count == 1
                ? 0
                : SherpaDecodeCoordinator.BoundaryContextSampleCount;
            if (i > 0)
                Assert.Equal(context, chunk.OwnedStart - chunk.Start);
            if (i < chunks.Count - 1)
                Assert.Equal(context, chunk.End - chunk.OwnedEnd);
            // Parakeet decodes a short chunk of real speech to nothing.
            if (chunks.Count > 1)
                Assert.True(chunk.OwnedEnd - chunk.OwnedStart >= 5 * SampleRate);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PlanChunks_CutsInThePauseRatherThanThroughSpeech(bool canary)
    {
        var audio = Speech(40 * SampleRate);
        // A 200 ms pause inside the boundary search window of the first cut.
        const int pauseStart = 13 * SampleRate;
        Array.Clear(audio, pauseStart, SampleRate / 5);

        var cut = SherpaDecodeCoordinator.PlanChunks(audio, canary)[0].OwnedEnd;

        Assert.InRange(cut, pauseStart, pauseStart + SampleRate / 5);
    }

    [Fact]
    public void Canary_KeepsAWordGenuinelyRepeatedAcrossACut()
    {
        var payloads = new Queue<string>(
            [
                """{"text":"I said that","lang":"en"}""",
                """{"text":"that is fine.","lang":"en"}""",
            ]
        );
        var samples = new List<int>();
        var coordinator = new SherpaDecodeCoordinator(chunk =>
        {
            samples.Add(chunk.Length);
            return new SherpaDecodeChunk(payloads.Dequeue());
        });
        var audio = Speech(SherpaDecodeCoordinator.MaximumChunkSampleCount + SampleRate);

        var result = coordinator.Decode(audio, parseCanaryPayload: true, CancellationToken.None);

        Assert.Equal("I said that that is fine.", result.Text);
        Assert.Equal("en", result.DetectedLanguage);
        Assert.Empty(result.TokenTimings);
        // Non-overlapping chunks decode each sample exactly once.
        Assert.Equal(audio.Length, samples.Sum());
    }

    [Fact]
    public void Canary_MinuteLongRecording_KeepsEverySectionAndSkipsEmptyChunks()
    {
        var audio = Speech(61 * SampleRate);
        var chunks = SherpaDecodeCoordinator.PlanChunks(audio, true);
        var chunkCount = chunks.Count;
        // The second chunk really is silent, so its empty decode is not retried.
        Array.Clear(audio, chunks[1].Start, chunks[1].End - chunks[1].Start);
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
        {
            var i = index++;
            return new SherpaDecodeChunk(
                i == 1 ? """{"text":"","lang":"en"}""" : $$"""{"text":"section {{i}}","lang":"de"}"""
            );
        });

        var result = coordinator.Decode(audio, parseCanaryPayload: true, CancellationToken.None);

        Assert.True(chunkCount >= 5);
        Assert.Equal(chunkCount, index);
        var expected = string.Join(
            ' ',
            Enumerable.Range(0, chunkCount).Where(i => i != 1).Select(i => $"section {i}")
        );
        Assert.Equal(expected, result.Text);
        Assert.Equal("de", result.DetectedLanguage);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.08)]
    [InlineData(-0.08)]
    [InlineData(0.15)]
    [InlineData(-0.15)]
    public void Transducer_BoundaryWordIsKeptOnceWithAbsoluteTimings(double laterChunkJitter)
    {
        var audio = Speech(20 * SampleRate);
        var cut = SherpaDecodeCoordinator.PlanChunks(audio, false)[0].OwnedEnd / (double)SampleRate;
        // "fox" starts exactly on the cut; the later chunk times it with jitter.
        var words = new[]
        {
            new Word("the", 1.0),
            new Word("quick", cut - 1.0),
            new Word("brown", cut - 0.5),
            new Word("fox", cut),
            new Word("jumps", cut + 0.4),
            new Word("high.", cut + 2.0),
        };

        var result = DecodeTransducer(audio, words, chunkIndex => chunkIndex == 0 ? 0 : laterChunkJitter);

        Assert.Equal("the quick brown fox jumps high.", result.Text);
        AssertTimingsValid(result, audio);
        Assert.Equal(words.Length, result.TokenTimings.Count);
        Assert.Equal(1.0, result.TokenTimings[0].StartSeconds, 6);
        Assert.Equal(cut + 2.0 + laterChunkJitter, result.TokenTimings[^1].StartSeconds, 4);
    }

    [Fact]
    public void Transducer_UnknownTokenOnTheCut_LeavesNeitherTheTextNorTheTimings()
    {
        var audio = Speech(20 * SampleRate);
        var cut = SherpaDecodeCoordinator.PlanChunks(audio, false)[0].OwnedEnd / (double)SampleRate;
        var words = new[]
        {
            new Word("the", cut - 1.0),
            new Word("<unk>", cut - 0.1, Duration: 0.1),
            new Word("deal", cut + 0.3),
            new Word("closed.", cut + 2.0),
        };

        var result = DecodeTransducer(audio, words, _ => 0);

        Assert.Equal("the deal closed.", result.Text);
        Assert.Equal(["▁the", "▁deal", "▁closed."], result.TokenTimings.Select(timing => timing.Text));
        AssertTimingsValid(result, audio);
    }

    [Theory]
    // On the cut: both copies are complete.
    [InlineData("τη<unk>", "τη", -0.30, 0.35, -0.05, 0.2, "της")]
    [InlineData("τη", "τη<unk>", -0.30, 0.35, -0.05, 0.2, "της")]
    [InlineData("τη<unk>,", "τη", -0.30, 0.35, -0.05, 0.2, "της,")]
    [InlineData("M<unk>A", "MA", -0.30, 0.35, -0.05, 0.2, "M&A")]
    // The earlier copy with the marker is cut off at its chunk's end.
    [InlineData("τη<unk>", "τη", 0.15, 0.35, 0.2, 0.4, "της")]
    public void Transducer_SharedWordWithAnUnknownMarkerInOneCopy_IsKeptOnceWithItsCharacter(
        string earlierText,
        string laterText,
        double earlierStart,
        double earlierDuration,
        double laterStart,
        double laterDuration,
        string expected
    )
    {
        var audio = Speech(20 * SampleRate);
        var chunks = SherpaDecodeCoordinator.PlanChunks(audio, false);
        var cut = chunks[0].OwnedEnd / (double)SampleRate;
        var laterOffset = cut - chunks[1].Start / (double)SampleRate;
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                ? OneWord(earlierText, cut + earlierStart, earlierDuration)
                : OneWord(laterText, laterOffset + laterStart, laterDuration)
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal(expected, result.Text);
        Assert.NotEmpty(result.TokenTimings);
        AssertTimingsValid(result, audio);
        return;

        // The marker is its own token, as in Parakeet's output.
        static SherpaDecodeChunk OneWord(string text, double start, double duration)
        {
            var tokens = ("▁" + text)
                .Replace("<unk>", "|<unk>|")
                .Split('|', StringSplitOptions.RemoveEmptyEntries);
            var piece = duration / tokens.Length;
            return new SherpaDecodeChunk(
                text,
                tokens,
                [.. tokens.Select((_, i) => (float)(start + i * piece))],
                [.. tokens.Select(_ => (float)piece)]
            );
        }
    }

    [Theory]
    [InlineData("μέσα στη<unk>", "στη πόλη", "μέσα στης πόλη")]
    [InlineData("μέσα στη", "στη<unk> πόλη", "μέσα στης πόλη")]
    // A marker alone is not the same word as other text without letters.
    [InlineData("one <unk>", "… two", "one… two")]
    public void Transducer_UntimedFallback_MatchesWordsWithoutTheUnknownMarker(
        string earlier,
        string later,
        string expected
    )
    {
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ => new SherpaDecodeChunk(index++ == 0 ? earlier : later));

        var result = coordinator.Decode(Speech(20 * SampleRate), parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal(expected, result.Text);
    }

    [Fact]
    public void Transducer_FallbackAfterARepeatedWord_SeamsOnTheCopyWithTheSameMarker()
    {
        var audio = Speech(20 * SampleRate);
        var cut = SherpaDecodeCoordinator.PlanChunks(audio, false)[0].OwnedEnd / (double)SampleRate;
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                ? new SherpaDecodeChunk(
                    "μέσα στη<unk> στη",
                    ["▁μέσα", "▁στη", "<unk>", "▁στη"],
                    [(float)(cut - 1.0), (float)(cut - 0.4), (float)(cut - 0.2), (float)(cut + 0.1)],
                    [0.25f, 0.2f, 0.1f, 0.2f]
                )
                : new SherpaDecodeChunk("στη<unk> πόλη")
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("μέσα στης πόλη", result.Text);
    }

    [Fact]
    public void Transducer_KeepsAWordGenuinelyRepeatedAcrossACut()
    {
        var audio = Speech(20 * SampleRate);
        var cut = SherpaDecodeCoordinator.PlanChunks(audio, false)[0].OwnedEnd / (double)SampleRate;
        var words = new[]
        {
            new Word("I", cut - 1.2),
            new Word("said", cut - 0.8),
            new Word("that", cut - 0.3),
            new Word("that", cut + 0.05),
            new Word("twice", cut + 0.4),
        };

        var result = DecodeTransducer(audio, words, _ => 0);

        Assert.Equal("I said that that twice", result.Text);
        Assert.Equal(words.Length, result.TokenTimings.Count);
        AssertTimingsValid(result, audio);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.08)]
    [InlineData(-0.08)]
    public void Transducer_KeepsCloseRepetitionsOnTheCutOneToOne(double laterChunkJitter)
    {
        var audio = Speech(20 * SampleRate);
        var cut = SherpaDecodeCoordinator.PlanChunks(audio, false)[0].OwnedEnd / (double)SampleRate;
        // Both chunks hear both occurrences; one kept "no" must not cancel two.
        var words = new[]
        {
            new Word("no", cut - 0.1, Duration: 0.1),
            new Word("no", cut + 0.02, Duration: 0.1),
            new Word("thanks", cut + 0.3),
        };

        var result = DecodeTransducer(audio, words, chunkIndex => chunkIndex == 0 ? 0 : laterChunkJitter);

        Assert.Equal("no no thanks", result.Text);
        AssertTimingsValid(result, audio);
    }

    [Theory]
    [InlineData(0.3)]
    // Near the later chunk's first sample, where clipped words are also handled.
    [InlineData(0.4)]
    [InlineData(0.45)]
    public void Transducer_KeepsALongWordHeardWholeOnlyByTheLaterChunk(double secondsBeforeCut)
    {
        var audio = Speech(20 * SampleRate);
        var cut = SherpaDecodeCoordinator.PlanChunks(audio, false)[0].OwnedEnd / (double)SampleRate;
        // The earlier chunk ends 0.5 s after the cut, before this word does.
        var words = new[]
        {
            new Word("before", cut - 1.0),
            new Word("supercalifragilistic", cut - secondsBeforeCut, Duration: 1.0),
            new Word("after", cut + 1.0),
        };

        var result = DecodeTransducer(audio, words, _ => 0);

        Assert.Equal("before supercalifragilistic after", result.Text);
        Assert.Equal(3, result.TokenTimings.Count);
        AssertTimingsValid(result, audio);
    }

    [Fact]
    public void Transducer_MatchesRepeatedBoundaryWordsInOrder()
    {
        var audio = Speech(20 * SampleRate);
        var cut = SherpaDecodeCoordinator.PlanChunks(audio, false)[0].OwnedEnd / (double)SampleRate;
        // The later chunk times both kept copies 0.15 s late.
        var words = new[]
        {
            new Word("no", cut - 0.2, Duration: 0.1),
            new Word("no", cut - 0.08, Duration: 0.1),
        };

        var result = DecodeTransducer(audio, words, chunkIndex => chunkIndex == 0 ? 0 : 0.15);

        Assert.Equal("no no", result.Text);
        AssertTimingsValid(result, audio);
    }

    [Fact]
    public void Transducer_ReplacesAWordTheEarlierChunkHeardTruncated()
    {
        var audio = Speech(20 * SampleRate);
        var chunks = SherpaDecodeCoordinator.PlanChunks(audio, false);
        var cut = chunks[0].OwnedEnd / (double)SampleRate;
        var laterStart = chunks[1].Start / (double)SampleRate;
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                // Runs to the end of the earlier chunk's audio, 0.5 s after the cut.
                ? new SherpaDecodeChunk(
                    "before super",
                    ["▁before", "▁super"],
                    [(float)(cut - 1.0), (float)(cut - 0.3)],
                    [0.25f, 0.8f]
                )
                : new SherpaDecodeChunk(
                    "supercalifragilistic after",
                    ["▁supercalifragilistic", "▁after"],
                    [(float)(cut - 0.3 - laterStart), (float)(cut + 1.0 - laterStart)],
                    [1.0f, 0.25f]
                )
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("before supercalifragilistic after", result.Text);
        Assert.Equal(3, result.TokenTimings.Count);
        AssertTimingsValid(result, audio);
    }

    [Theory]
    [InlineData(0.0)]
    // Past the clip allowance, but still overlapping the kept copy of the same word.
    [InlineData(0.18)]
    public void Transducer_DropsAWordClippedAtTheLaterChunksLeadingEdge(double clippedStartOffset)
    {
        var audio = Speech(20 * SampleRate);
        var chunks = SherpaDecodeCoordinator.PlanChunks(audio, false);
        var cut = chunks[0].OwnedEnd / (double)SampleRate;
        var laterStart = chunks[1].Start / (double)SampleRate;
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                ? new SherpaDecodeChunk(
                    "quick brown fox",
                    ["▁quick", "▁brown", "▁fox"],
                    [(float)(cut - 1.2), (float)(laterStart - 0.2), (float)(cut + 0.1)],
                    [0.25f, 0.45f, 0.25f]
                )
                // The later chunk begins inside "brown" and hears only its tail.
                : new SherpaDecodeChunk(
                    "brown fox jumps",
                    ["▁brown", "▁fox", "▁jumps"],
                    [(float)clippedStartOffset, (float)(cut + 0.1 - laterStart), (float)(cut + 1.0 - laterStart)],
                    [0.05f, 0.25f, 0.25f]
                )
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("quick brown fox jumps", result.Text);
        AssertTimingsValid(result, audio);
    }

    [Fact]
    public void Transducer_ClippedCopyCancelsOnlyOneLaterRepetition()
    {
        AssertClippedCopyCancelsOnlyOneRepetition(sharedFox: false);
    }

    // A shared word after the repetition becomes the anchor instead, and the earlier
    // chunk, which owns that audio, heard one long "no".
    [Fact]
    public void Transducer_BeforeASharedAnchor_TheEarlierChunksReadingWins()
    {
        AssertClippedCopyCancelsOnlyOneRepetition(sharedFox: true);
    }

    private static void AssertClippedCopyCancelsOnlyOneRepetition(bool sharedFox)
    {
        var audio = Speech(20 * SampleRate);
        var chunks = SherpaDecodeCoordinator.PlanChunks(audio, false);
        var cut = chunks[0].OwnedEnd / (double)SampleRate;
        var laterStart = chunks[1].Start / (double)SampleRate;
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                ? sharedFox
                    ? new SherpaDecodeChunk("no fox", ["▁no", "▁fox"], [(float)(cut - 0.7), (float)(cut + 0.1)], [0.7f, 0.2f])
                    : new SherpaDecodeChunk("no", ["▁no"], [(float)(cut - 0.7)], [0.7f])
                // A clipped copy of the kept "no", then a genuine repetition.
                : sharedFox
                    ? new SherpaDecodeChunk(
                        "no no fox",
                        ["▁no", "▁no", "▁fox"],
                        [0f, (float)(cut - 0.08 - laterStart), (float)(cut + 0.1 - laterStart)],
                        [0.42f, 0.25f, 0.2f]
                    )
                    : new SherpaDecodeChunk(
                        "no no",
                        ["▁no", "▁no"],
                        [0f, (float)(cut - 0.08 - laterStart)],
                        [0.42f, 0.25f]
                    )
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal(sharedFox ? "no fox" : "no no", result.Text);
        AssertTimingsValid(result, audio);
    }

    [Fact]
    public void Transducer_ZeroTerminalDurationDoesNotReplaceAnEarlierWord()
    {
        var audio = Speech(20 * SampleRate);
        var chunks = SherpaDecodeCoordinator.PlanChunks(audio, false);
        var cut = chunks[0].OwnedEnd / (double)SampleRate;
        var laterStart = chunks[1].Start / (double)SampleRate;
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                // A zero duration stretches "before" to the chunk's end.
                ? new SherpaDecodeChunk("before", ["▁before"], [(float)(cut - 1.0)], [0f])
                : new SherpaDecodeChunk(
                    "supercalifragilistic",
                    ["▁supercalifragilistic"],
                    [(float)(cut - 0.3 - laterStart)],
                    [1.0f]
                )
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("before supercalifragilistic", result.Text);
        AssertTimingsValid(result, audio);
    }

    // Measured on real dictation: the earlier chunk times shared words about 0.16 s
    // early and the later one about 0.14 s late, so copies can start 0.3 s apart.
    [Fact]
    public void Transducer_SharedPhraseTimedApartByBothChunks_IsKeptOnce()
    {
        var audio = Speech(20 * SampleRate);
        var cut = SherpaDecodeCoordinator.PlanChunks(audio, false)[0].OwnedEnd / (double)SampleRate;
        var words = new[]
        {
            new Word("an", cut - 1.5),
            new Word("account", cut - 1.2),
            new Word("that", cut - 0.9),
            new Word("would", cut - 0.45, Duration: 0.2),
            new Word("just", cut - 0.2, Duration: 0.15),
            new Word("be", cut - 0.04, Duration: 0.12),
            new Word("a", cut + 0.1, Duration: 0.1),
            new Word("drop", cut + 0.22, Duration: 0.2),
            new Word("at", cut + 0.6),
        };

        var result = DecodeTransducer(audio, words, chunkIndex => chunkIndex == 0 ? -0.16 : 0.14);

        Assert.Equal("an account that would just be a drop at", result.Text);
        Assert.Equal(words.Length, result.TokenTimings.Count);
        AssertTimingsValid(result, audio);
    }

    [Fact]
    public void Transducer_RepetitionTimedApartByBothChunks_KeepsBothCopies()
    {
        var audio = Speech(20 * SampleRate);
        var cut = SherpaDecodeCoordinator.PlanChunks(audio, false)[0].OwnedEnd / (double)SampleRate;
        var words = new[]
        {
            new Word("no", cut - 0.3, Duration: 0.15),
            new Word("no", cut - 0.05, Duration: 0.15),
            new Word("thanks", cut + 0.15),
        };

        var result = DecodeTransducer(audio, words, chunkIndex => chunkIndex == 0 ? -0.16 : 0.14);

        Assert.Equal("no no thanks", result.Text);
        AssertTimingsValid(result, audio);
    }

    [Fact]
    public void Transducer_OppositeClockDrift_KeepsWordOrder()
    {
        var audio = Speech(20 * SampleRate);
        var cut = SherpaDecodeCoordinator.PlanChunks(audio, false)[0].OwnedEnd / (double)SampleRate;
        var words = new[]
        {
            new Word("just", cut - 0.25, Duration: 0.08),
            new Word("be", cut - 0.15, Duration: 0.08),
            new Word("there", cut + 0.2),
        };

        var result = DecodeTransducer(audio, words, chunkIndex => chunkIndex == 0 ? 0.07 : -0.07);

        Assert.Equal("just be there", result.Text);
        Assert.Equal(3, result.TokenTimings.Count);
        AssertTimingsValid(result, audio);
    }

    [Fact]
    public void Transducer_RepetitionHeardOnceByTheLaterChunk_PairsWithItsOwnCopy()
    {
        var audio = Speech(20 * SampleRate);
        var cut = SherpaDecodeCoordinator.PlanChunks(audio, false)[0].OwnedEnd / (double)SampleRate;
        // The later chunk starts 0.5 s before the cut, so it hears only the second "no".
        var words = new[]
        {
            new Word("no", cut - 0.65, Duration: 0.1),
            new Word("no", cut - 0.25, Duration: 0.1),
            new Word("thanks", cut + 0.5),
        };

        var result = DecodeTransducer(audio, words, _ => 0);

        Assert.Equal("no no thanks", result.Text);
        AssertTimingsValid(result, audio);
    }

    [Fact]
    public void Transducer_LongWordHeardOnlyLater_SurvivesASmallOverlapWithItsNeighbour()
    {
        var audio = Speech(20 * SampleRate);
        var chunks = SherpaDecodeCoordinator.PlanChunks(audio, false);
        var cut = chunks[0].OwnedEnd / (double)SampleRate;
        var laterStart = chunks[1].Start / (double)SampleRate;
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                ? new SherpaDecodeChunk("before", ["▁before"], [(float)(cut - 0.54)], [0.25f])
                : new SherpaDecodeChunk(
                    "supercalifragilistic after",
                    ["▁supercalifragilistic", "▁after"],
                    [(float)(cut - 0.35 - laterStart), (float)(cut + 1.0 - laterStart)],
                    [1.0f, 0.25f]
                )
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("before supercalifragilistic after", result.Text);
    }

    [Theory]
    [InlineData(0.3f)]
    // Only a short tail: the copies overlap by less than clock drift.
    [InlineData(0.08f)]
    public void Transducer_LongWordEndingInTheSharedAudio_IsKeptOnce(float laterCopyDuration)
    {
        var audio = Speech(20 * SampleRate);
        var chunks = SherpaDecodeCoordinator.PlanChunks(audio, false);
        var cut = chunks[0].OwnedEnd / (double)SampleRate;
        var laterStart = chunks[1].Start / (double)SampleRate;
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                ? new SherpaDecodeChunk("hello", ["▁hello"], [(float)(cut - 1.1)], [1.0f])
                // The later chunk hears only the end of "hello".
                : new SherpaDecodeChunk(
                    "hello world",
                    ["▁hello", "▁world"],
                    [(float)(cut - 0.4 - laterStart), (float)(cut + 0.3 - laterStart)],
                    [laterCopyDuration, 0.3f]
                )
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("hello world", result.Text);
    }

    [Fact]
    public void Transducer_RepetitionBeforeTheSharedAudio_IsNotPairedAway()
    {
        var audio = Speech(20 * SampleRate);
        var chunks = SherpaDecodeCoordinator.PlanChunks(audio, false);
        var cut = chunks[0].OwnedEnd / (double)SampleRate;
        var laterStart = chunks[1].Start / (double)SampleRate;
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                // The first "no" ends before the later chunk's audio begins.
                ? new SherpaDecodeChunk("no", ["▁no"], [(float)(cut - 0.7)], [0.15f])
                : new SherpaDecodeChunk("no", ["▁no"], [(float)(cut - 0.25 - laterStart)], [0.8f])
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("no no", result.Text);
    }

    [Fact]
    public void Transducer_WordOnlyTheNonOwningLaterChunkHeard_IsDropped()
    {
        var audio = Speech(20 * SampleRate);
        var chunks = SherpaDecodeCoordinator.PlanChunks(audio, false);
        var cut = chunks[0].OwnedEnd / (double)SampleRate;
        var laterStart = chunks[1].Start / (double)SampleRate;
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                ? new SherpaDecodeChunk("before", ["▁before"], [(float)(cut - 0.6)], [0.35f])
                : new SherpaDecodeChunk(
                    "a test",
                    ["▁a", "▁test"],
                    [(float)(cut - 0.3 - laterStart), (float)(cut + 0.4 - laterStart)],
                    [0.08f, 0.3f]
                )
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        // The earlier chunk owns the audio before the cut and heard no "a" there.
        Assert.Equal("before test", result.Text);
    }

    [Fact]
    public void Transducer_FullerReadingNearTheLaterEdge_ReplacesATruncatedWord()
    {
        var audio = Speech(20 * SampleRate);
        var chunks = SherpaDecodeCoordinator.PlanChunks(audio, false);
        var cut = chunks[0].OwnedEnd / (double)SampleRate;
        var laterStart = chunks[1].Start / (double)SampleRate;
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                // "super" runs to the end of the earlier chunk's audio.
                ? new SherpaDecodeChunk(
                    "before super",
                    ["▁before", "▁super"],
                    [(float)(cut - 1.2), (float)(cut - 0.45)],
                    [0.25f, 0.95f]
                )
                // The complete word starts 50 ms into the later chunk.
                : new SherpaDecodeChunk(
                    "supercalifragilistic after",
                    ["▁supercalifragilistic", "▁after"],
                    [(float)(cut - 0.45 - laterStart), (float)(cut + 1.0 - laterStart)],
                    [1.2f, 0.25f]
                )
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("before supercalifragilistic after", result.Text);
    }

    [Fact]
    public void Transducer_WordOnlyTheNonOwningEarlierChunkHeard_IsDropped()
    {
        var audio = Speech(20 * SampleRate);
        var chunks = SherpaDecodeCoordinator.PlanChunks(audio, false);
        var cut = chunks[0].OwnedEnd / (double)SampleRate;
        var laterStart = chunks[1].Start / (double)SampleRate;
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                ? new SherpaDecodeChunk("go now", ["▁go", "▁now"], [(float)(cut - 0.3), (float)(cut - 0.03)], [0.3f, 0.25f])
                // The later chunk owns the audio after "go" and heard nothing there.
                : new SherpaDecodeChunk("go", ["▁go"], [(float)(cut - 0.15 - laterStart)], [0.3f])
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("go", result.Text);
    }

    [Fact]
    public void Transducer_LaterCopyDriftingPastTheSharedAudio_IsKeptOnce()
    {
        var audio = Speech(20 * SampleRate);
        var chunks = SherpaDecodeCoordinator.PlanChunks(audio, false);
        var cut = chunks[0].OwnedEnd / (double)SampleRate;
        var laterStart = chunks[1].Start / (double)SampleRate;
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                ? new SherpaDecodeChunk("we go", ["▁we", "▁go"], [(float)(cut - 0.3), (float)(cut + 0.35)], [0.2f, 0.1f])
                // The later copy of "go" runs 0.2 s late, past the earlier chunk's audio.
                : new SherpaDecodeChunk(
                    "we go home",
                    ["▁we", "▁go", "▁home"],
                    [(float)(cut - 0.1 - laterStart), (float)(cut + 0.55 - laterStart), (float)(cut + 0.9 - laterStart)],
                    [0.2f, 0.1f, 0.3f]
                )
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("we go home", result.Text);
    }

    [Fact]
    public void Transducer_OverlappingCopyCancelsOnlyOneRepetition()
    {
        var audio = Speech(20 * SampleRate);
        var chunks = SherpaDecodeCoordinator.PlanChunks(audio, false);
        var cut = chunks[0].OwnedEnd / (double)SampleRate;
        var laterStart = chunks[1].Start / (double)SampleRate;
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                ? new SherpaDecodeChunk("no", ["▁no"], [(float)(cut - 1.1)], [1.1f])
                // A clipped copy starting 0.6 s later, then a genuine repetition.
                : new SherpaDecodeChunk(
                    "no no",
                    ["▁no", "▁no"],
                    [(float)(cut - 0.5 - laterStart), (float)(cut - 0.08 - laterStart)],
                    [0.42f, 0.25f]
                )
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("no no", result.Text);
    }

    [Fact]
    public void Transducer_TruncatedWordGivesWayToTheReadingMostlyAfterTheCut()
    {
        var audio = Speech(20 * SampleRate);
        var chunks = SherpaDecodeCoordinator.PlanChunks(audio, false);
        var cut = chunks[0].OwnedEnd / (double)SampleRate;
        var laterStart = chunks[1].Start / (double)SampleRate;
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                ? new SherpaDecodeChunk(
                    "before super",
                    ["▁before", "▁super"],
                    [(float)(cut - 0.65), (float)(cut - 0.3)],
                    [0.3f, 0.8f]
                )
                // Starts at the later chunk's edge and overlaps "before".
                : new SherpaDecodeChunk(
                    "supercalifragilistic",
                    ["▁supercalifragilistic"],
                    [(float)(cut - 0.45 - laterStart)],
                    [1.2f]
                )
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("before supercalifragilistic", result.Text);
    }

    [Fact]
    public void Transducer_ConflictingUnownedReadings_KeepOnlyTheLaterChunks()
    {
        var audio = Speech(20 * SampleRate);
        var chunks = SherpaDecodeCoordinator.PlanChunks(audio, false);
        var cut = chunks[0].OwnedEnd / (double)SampleRate;
        var laterStart = chunks[1].Start / (double)SampleRate;
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                ? new SherpaDecodeChunk("colour", ["▁colour"], [(float)(cut + 0.05)], [0.3f])
                : new SherpaDecodeChunk("color", ["▁color"], [(float)(cut - 0.05 - laterStart)], [0.3f])
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("color", result.Text);
    }

    [Theory]
    // Real decodes. Ultra: both chunks heard "Production"; Fluid Speech Pro: "a chemical's"; TDT v3: "Procter".
    [InlineData("score productions", -0.78, 0.48, -0.30, 0.40, "production design", 0.06, 0.32, 0.54, 0.64, "score production design")]
    [InlineData("a chemical", -0.62, 0.16, -0.46, 0.32, "chemical's pH", -0.26, 0.64, 0.38, 0.48, "a chemical's pH")]
    [InlineData("Friday Proctor", -0.82, 0.56, -0.26, 0.32, "Procter Gamble", -0.02, 0.48, 0.54, 0.64, "Friday Procter Gamble")]
    [InlineData("la première", -0.50, 0.10, -0.30, 0.40, "premiere est", 0.00, 0.32, 0.54, 0.30, "la premiere est")]
    [InlineData("это большой", -0.60, 0.20, -0.30, 0.40, "большая река", 0.00, 0.40, 0.54, 0.30, "это большая река")]
    public void Transducer_OneWordSpelledDifferentlyByEachChunk_IsKeptOnce(
        string earlierText, double a1, double aLength1, double a2, double aLength2,
        string laterText, double b1, double bLength1, double b2, double bLength2,
        string expected
    )
    {
        var (result, audio) = DecodeSeam(
            Heard(earlierText, (a1, aLength1), (a2, aLength2)),
            Heard(laterText, (b1, bLength1), (b2, bLength2))
        );

        Assert.Equal(expected, result.Text);
        AssertTimingsValid(result, audio);
    }

    [Fact]
    public void Transducer_WordsSpelledDifferentlyByEachChunk_AreKeptOnceAlthoughTheirTimesDoNotOverlap()
    {
        // Real decode (Fluid Speech Pro).
        var (result, audio) = DecodeSeam(
            Heard("and Spincer. Reed page", (-0.94, 0.08), (-0.86, 0.56), (-0.30, 0.24), (0.02, 0.16)),
            Heard("Spencer. Read pages 10", (-0.34, 0.40), (0.06, 0.32), (0.38, 0.40), (0.78, 0.24))
        );

        Assert.Equal("and Spincer. Read pages 10", result.Text);
        AssertTimingsValid(result, audio);
    }

    [Fact]
    public void Transducer_AlikeNeighboursAfterAWordFromBeforeTheSharedAudio_AreBothKept()
    {
        // Only "production", which starts before the shared audio, overlaps its counterpart.
        var (result, audio) = DecodeSeam(
            Heard("production designs", (-0.80, 0.60), (-0.15, 0.15)),
            Heard("productions design", (-0.40, 0.10), (0.10, 0.10))
        );

        Assert.Equal("production designs design", result.Text);
        AssertTimingsValid(result, audio);
    }

    [Theory]
    // Two alike words, each heard by one chunk only: they follow one another, however close.
    [InlineData("Reed", -0.35, 0.33, "read", 0.00, 0.30)]
    [InlineData("to", -0.20, 0.20, "two", 0.00, 0.30)]
    [InlineData("four", -0.40, 0.30, "for", 0.05, 0.20)]
    [InlineData("Reed page", -0.42, 0.10, "read pages", 0.02, 0.10)]
    [InlineData("der", -0.20, 0.16, "den", 0.02, 0.16)]
    // Times that drifted into a small overlap.
    [InlineData("for", -0.24, 0.26, "four", -0.02, 0.26)]
    [InlineData("better", -0.30, 0.34, "butter", -0.04, 0.40)]
    // A long first word runs into the shared audio, up to the next one.
    [InlineData("hour", -0.90, 0.95, "our", -0.05, 0.30)]
    // Real decode (Ultra): overlapping times, but not one word.
    [InlineData("environment", -1.89, 2.08, "MS", 0.14, 0.80)]
    public void Transducer_DifferentNeighboursEachHeardByOneChunk_AreBothKept(
        string earlier, double earlierStart, double earlierLength,
        string later, double laterStart, double laterLength
    )
    {
        var (result, audio) = DecodeSeam(
            Heard(earlier, [.. earlier.Split(' ').Select((_, i) => (earlierStart + i * 0.22, earlierLength))]),
            Heard(later, [.. later.Split(' ').Select((_, i) => (laterStart + i * 0.22, laterLength))])
        );

        Assert.Equal($"{earlier} {later}", result.Text);
        AssertTimingsValid(result, audio);
    }

    [Theory]
    [InlineData("had had")]
    [InlineData("no no")]
    [InlineData("very very")]
    [InlineData("Reed read")]
    [InlineData("to two")]
    [InlineData("her hers")]
    public void Transducer_AlikeNeighboursHeardByBothChunks_AreBothKept(string pair)
    {
        // Every place on the cut, with both chunks drifting as measured on real speech.
        for (var shift = -0.7; shift <= 0.5; shift += 0.02)
        {
            foreach (var (earlierDrift, laterDrift) in new[] { (0.0, 0.0), (-0.16, 0.14), (-0.3, 0.06) })
            {
                var audio = Speech(20 * SampleRate);
                var cut = SherpaDecodeCoordinator.PlanChunks(audio, false)[0].OwnedEnd / (double)SampleRate;
                var words = new[]
                {
                    new Word("say", cut + shift - 0.35, Duration: 0.2),
                    new Word(pair.Split(' ')[0], cut + shift, Duration: 0.15),
                    new Word(pair.Split(' ')[1], cut + shift + 0.18, Duration: 0.15),
                    new Word("today", cut + shift + 0.4, Duration: 0.2),
                };

                var result = DecodeTransducer(audio, words, chunkIndex => chunkIndex == 0 ? earlierDrift : laterDrift);

                Assert.Equal($"say {pair} today", result.Text);
            }
        }
    }

    [Fact]
    public void Transducer_WordTheLaterChunkMissed_IsKeptInOrder()
    {
        // Real decode (Fluid Speech Pro): "cleared" lies mostly after the cut.
        var (result, audio) = DecodeSeam(
            Heard("had cleared", (-0.27, 0.24), (-0.03, 0.48)),
            Heard("please remember", (0.62, 0.32), (0.94, 0.32))
        );

        Assert.Equal("had cleared please remember", result.Text);
        Assert.Equal(4, result.TokenTimings.Count);
        AssertTimingsValid(result, audio);
    }

    [Fact]
    public void Transducer_WordsTheEarlierChunkMissed_AreKeptInOrder()
    {
        // The first starts one frame into the later chunk; the last three share their start.
        var (result, audio) = DecodeSeam(
            Heard("others", (-1.2, 0.3)),
            Heard("Northern in the Marianas", (-0.42, 0.24), (-0.1, 0.08), (-0.1, 0.08), (-0.1, 0.8))
        );

        Assert.Equal("others Northern in the Marianas", result.Text);
        Assert.Equal(5, result.TokenTimings.Count);
        AssertTimingsValid(result, audio);
    }

    [Fact]
    public void Transducer_MissedWordStartingWithAKeptWord_KeepsItsChunksOrder()
    {
        var (laterMissed, laterAudio) = DecodeSeam(
            Heard("Northern in", (-0.1, 0.4), (-0.1, 0.08)),
            Heard("please", (0.9, 0.2))
        );
        var (earlierMissed, earlierAudio) = DecodeSeam(
            Heard("others", (-1.2, 0.3)),
            Heard("Northern in", (-0.1, 0.8), (-0.1, 0.08))
        );

        Assert.Equal("Northern in please", laterMissed.Text);
        Assert.Equal("others Northern in", earlierMissed.Text);
        AssertTimingsValid(laterMissed, laterAudio);
        AssertTimingsValid(earlierMissed, earlierAudio);
    }

    [Fact]
    public void Transducer_AlikeWordsTheLaterChunkHeardFirst_AreBothKept()
    {
        // The later chunk's words end before the earlier chunk's alike words start.
        var (one, _) = DecodeSeam(
            Heard("production stop", (-0.2, 0.1), (0.0, 0.1)),
            Heard("productions", (-0.4, 0.1))
        );
        var (two, _) = DecodeSeam(
            Heard("production designs stop", (-0.24, 0.06), (-0.16, 0.06), (0.0, 0.1)),
            Heard("productions design", (-0.44, 0.06), (-0.36, 0.06))
        );

        Assert.Equal("production productions", one.Text);
        Assert.Equal("production designs design", two.Text);
    }

    [Theory]
    // Real decode (Parakeet TDT v3): "stairs" is the end of "upstairs".
    [InlineData("from upstairs", -0.90, 0.16, -0.74, 0.40, "stairs Mr.", -0.34, 0.32, 0.14, 0.40, "from upstairs Mr.")]
    // The end of a long word whose times drifted 0.1 s apart.
    [InlineData("an international", -1.60, 0.10, -1.32, 0.80, "national team", -0.42, 0.36, 0.20, 0.30, "an international team")]
    // Cut off at the later chunk's first sample.
    [InlineData("one two", -2.60, 0.20, -2.30, 0.20, "terday we", -0.50, 0.30, 0.20, 0.20, "one two we")]
    // Real decode (Ultra): one "hanno", timed 0.51 s apart.
    [InlineData("scienziati hanno", -1.00, 0.95, -0.05, 0.32, "hanno potuto", 0.46, 0.32, 0.78, 0.56, "scienziati hanno potuto")]
    // Cut off at the earlier chunk's last sample.
    [InlineData("say super", -0.60, 0.30, 0.10, 0.60, "we go", 1.00, 0.20, 1.30, 0.20, "say we go")]
    // Two readings of the same audio.
    [InlineData("say divides", -0.60, 0.30, -0.20, 0.48, "Dividing by", 0.14, 0.72, 0.86, 0.24, "say Dividing by")]
    public void Transducer_FragmentOrOtherReading_IsNotAddedAsAMissedWord(
        string earlierText, double a1, double aLength1, double a2, double aLength2,
        string laterText, double b1, double bLength1, double b2, double bLength2,
        string expected
    )
    {
        var (result, audio) = DecodeSeam(
            Heard(earlierText, (a1, aLength1), (a2, aLength2)),
            Heard(laterText, (b1, bLength1), (b2, bLength2))
        );

        Assert.Equal(expected, result.Text);
        AssertTimingsValid(result, audio);
    }

    [Fact]
    public void Transducer_ShortAlternativesOverTheSameAudio_KeepOne()
    {
        var audio = Speech(20 * SampleRate);
        var chunks = SherpaDecodeCoordinator.PlanChunks(audio, false);
        var cut = chunks[0].OwnedEnd / (double)SampleRate;
        var laterStart = chunks[1].Start / (double)SampleRate;
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                ? new SherpaDecodeChunk("a", ["▁a"], [(float)(cut + 0.1)], [0.08f])
                : new SherpaDecodeChunk("the", ["▁the"], [(float)(cut + 0.1 - laterStart)], [0.08f])
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("the", result.Text);
    }

    [Fact]
    public void Transducer_PairedWordClippedByTheLaterChunk_KeepsTheCompleteTimings()
    {
        var audio = Speech(20 * SampleRate);
        var chunks = SherpaDecodeCoordinator.PlanChunks(audio, false);
        var cut = chunks[0].OwnedEnd / (double)SampleRate;
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                ? new SherpaDecodeChunk("hello", ["▁hello"], [(float)(cut - 1.1)], [1.0f])
                // The later chunk begins inside "hello".
                : new SherpaDecodeChunk("hello", ["▁hello"], [0f], [0.4f])
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("hello", result.Text);
        Assert.Equal(cut - 1.1, Assert.Single(result.TokenTimings).StartSeconds, 4);
    }

    [Theory]
    // Each reading's midpoint on the other side: both would be rejected.
    [InlineData(0.05, 0.2, -0.15, 0.2)]
    // Short readings further apart than the gap drift alone allows.
    [InlineData(0.10, 0.08, -0.20, 0.08)]
    // Each on its own side, overlapping by more than drift: both would be kept.
    [InlineData(-0.3, 0.4, -0.1, 0.4)]
    public void Transducer_ReadingsDriftingAcrossTheCutBothWays_KeepOne(
        double earlierStart,
        double earlierDuration,
        double laterStart,
        double laterDuration
    )
    {
        var audio = Speech(20 * SampleRate);
        var chunks = SherpaDecodeCoordinator.PlanChunks(audio, false);
        var cut = chunks[0].OwnedEnd / (double)SampleRate;
        var laterChunkStart = chunks[1].Start / (double)SampleRate;
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                ? new SherpaDecodeChunk("colour", ["▁colour"], [(float)(cut + earlierStart)], [(float)earlierDuration])
                : new SherpaDecodeChunk(
                    "color",
                    ["▁color"],
                    [(float)(cut + laterStart - laterChunkStart)],
                    [(float)laterDuration]
                )
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("color", result.Text);
    }

    [Fact]
    public void Transducer_FragmentAtTheLaterEdge_DoesNotReplaceACompleteNeighbour()
    {
        var audio = Speech(20 * SampleRate);
        var chunks = SherpaDecodeCoordinator.PlanChunks(audio, false);
        var cut = chunks[0].OwnedEnd / (double)SampleRate;
        var laterStart = chunks[1].Start / (double)SampleRate;
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                ? new SherpaDecodeChunk(
                    "hello super",
                    ["▁hello", "▁super"],
                    [(float)(cut - 0.6), (float)(cut - 0.2)],
                    [0.3f, 0.7f]
                )
                // "lo" is the tail of "hello" at the later chunk's first sample.
                : new SherpaDecodeChunk(
                    "lo supercalifragilistic",
                    ["▁lo", "▁supercalifragilistic"],
                    [(float)(cut - 0.5 - laterStart), (float)(cut - 0.2 - laterStart)],
                    [0.25f, 1.0f]
                )
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("hello supercalifragilistic", result.Text);
    }

    [Fact]
    public void Transducer_FragmentNextToAnAlreadyReplacedWord_IsNotRescued()
    {
        var audio = Speech(20 * SampleRate);
        var chunks = SherpaDecodeCoordinator.PlanChunks(audio, false);
        var cut = chunks[0].OwnedEnd / (double)SampleRate;
        var laterStart = chunks[1].Start / (double)SampleRate;
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                ? new SherpaDecodeChunk(
                    "hello super",
                    ["▁hello", "▁super"],
                    [(float)(cut - 0.65), (float)(cut + 0.01)],
                    [0.35f, 0.49f]
                )
                : new SherpaDecodeChunk(
                    "lo supercalifragilistic",
                    ["▁lo", "▁supercalifragilistic"],
                    [(float)(cut - 0.35 - laterStart), (float)(cut + 0.01 - laterStart)],
                    [0.23f, 1.0f]
                )
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("hello supercalifragilistic", result.Text);
    }

    [Fact]
    public void Transducer_SuffixAtTheLaterEdge_DoesNotReplaceTheCompleteWord()
    {
        var audio = Speech(20 * SampleRate);
        var chunks = SherpaDecodeCoordinator.PlanChunks(audio, false);
        var cut = chunks[0].OwnedEnd / (double)SampleRate;
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                ? new SherpaDecodeChunk("international", ["▁international"], [(float)(cut - 0.8)], [1.1f])
                // The later chunk starts mid-word and hears only its end.
                : new SherpaDecodeChunk("national", ["▁national"], [0f], [1.0f])
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("international", result.Text);
    }

    [Fact]
    public void Transducer_TerminalTokenStretchedToTheRecordingEnd_KeepsTimings()
    {
        // 16.08 s, with a pause steering the cut to where the last chunk's offset plus
        // its length rounds past the recording's end.
        float[] audio = [];
        IReadOnlyList<SherpaChunkWindow> chunks = [];
        for (var pause = 7 * SampleRate; pause < 9 * SampleRate; pause += SampleRate / 100)
        {
            audio = Speech(16 * SampleRate + 1280);
            Array.Clear(audio, pause, SampleRate / 50);
            chunks = SherpaDecodeCoordinator.PlanChunks(audio, false);
            if (
                chunks[1].Start / (double)SampleRate + (chunks[1].End - chunks[1].Start) / (double)SampleRate
                > audio.Length / (double)SampleRate
            )
                break;
        }
        Assert.True(
            chunks[1].Start / (double)SampleRate + (chunks[1].End - chunks[1].Start) / (double)SampleRate
                > audio.Length / (double)SampleRate
        );
        var cut = chunks[0].OwnedEnd / (double)SampleRate;
        var laterSeconds = (chunks[1].End - chunks[1].Start) / (double)SampleRate;
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                ? new SherpaDecodeChunk("hello", ["▁hello"], [(float)(cut - 2.0)], [0.3f])
                // A zero duration stretches "end" to the chunk's last sample.
                : new SherpaDecodeChunk("end", ["▁end"], [(float)(laterSeconds - 0.3)], [0f])
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("hello end", result.Text);
        Assert.Equal(2, result.TokenTimings.Count);
        Assert.Equal(audio.Length / (double)SampleRate, result.TokenTimings[^1].EndSeconds);
    }

    [Fact]
    public void Transducer_SilentChunkWithoutTimingArrays_KeepsTimings()
    {
        var audio = Speech(20 * SampleRate);
        var chunks = SherpaDecodeCoordinator.PlanChunks(audio, false);
        var cut = chunks[0].OwnedEnd / (double)SampleRate;
        // The second chunk really is silent, so its empty decode is not retried.
        Array.Clear(audio, chunks[1].Start, audio.Length - chunks[1].Start);
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                ? new SherpaDecodeChunk(
                    "hello world",
                    ["▁hello", "▁world"],
                    [(float)(cut - 3.0), (float)(cut - 2.5)],
                    [0.3f, 0.3f]
                )
                // sherpa's shape for a chunk with no speech.
                : new SherpaDecodeChunk("", [])
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("hello world", result.Text);
        Assert.Equal(2, result.TokenTimings.Count);
        AssertTimingsValid(result, audio);
    }

    [Fact]
    public void Transducer_MinuteLongRecording_KeepsEveryWordOnceWithSubwordTokens()
    {
        var audio = Speech(61 * SampleRate);
        // A two-piece word every 0.4 s, so words straddle every cut and context edge.
        var words = Enumerable
            .Range(0, 150)
            .Select(i => new Word($"w{i}", 0.2 + i * 0.4, Pieces: 2))
            .ToArray();

        var result = DecodeTransducer(audio, words, chunkIndex => chunkIndex % 2 == 0 ? 0.07 : -0.07);

        Assert.Equal(string.Join(' ', words.Select(word => word.Text)), result.Text);
        Assert.Equal(words.Length * 2, result.TokenTimings.Count);
        AssertTimingsValid(result, audio);
    }

    [Fact]
    public void Transducer_MalformedChunkTimings_KeepsTextAndPublishesNoTimings()
    {
        var audio = Speech(20 * SampleRate);
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                ? new SherpaDecodeChunk(
                    "the quick brown fox",
                    ["▁the", "▁quick", "▁brown", "▁fox"],
                    [0.1f, 0.2f, 0.3f, 0.4f]
                )
                : new SherpaDecodeChunk(
                    "Fox jumps high",
                    ["▁Fox", "▁jumps", "▁high"],
                    [0.3f, float.NaN, 0.5f]
                )
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("the quick brown fox jumps high", result.Text);
        Assert.Empty(result.TokenTimings);
    }

    [Fact]
    public void Transducer_MissingDurations_FallBackToText()
    {
        var audio = Speech(20 * SampleRate);
        var chunks = SherpaDecodeCoordinator.PlanChunks(audio, false);
        var cut = chunks[0].OwnedEnd / (double)SampleRate;
        var laterStart = chunks[1].Start / (double)SampleRate;
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                ? new SherpaDecodeChunk("hello", ["▁hello"], [(float)(cut - 0.7)])
                : new SherpaDecodeChunk(
                    "hello world",
                    ["▁hello", "▁world"],
                    [0f, (float)(cut + 0.5 - laterStart)]
                )
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("hello world", result.Text);
        Assert.Empty(result.TokenTimings);
    }

    [Theory]
    [InlineData("jumps high")]
    // Restates an owned word but still misses "fox".
    [InlineData("quick jumps high")]
    public void Transducer_FallbackKeepsTheTimedChunksTrailingContextWords(string untimedText)
    {
        var audio = Speech(20 * SampleRate);
        var cut = SherpaDecodeCoordinator.PlanChunks(audio, false)[0].OwnedEnd / (double)SampleRate;
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                // "fox" starts after the cut, in the timed chunk's trailing context.
                ? new SherpaDecodeChunk(
                    "the quick fox",
                    ["▁the", "▁quick", "▁fox"],
                    [(float)(cut - 1.0), (float)(cut - 0.5), (float)(cut + 0.1)],
                    [0.25f, 0.25f, 0.2f]
                )
                // Untimed, and it missed "fox" at its leading edge.
                : new SherpaDecodeChunk(untimedText)
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal(
            untimedText.StartsWith("quick", StringComparison.Ordinal)
                ? "the quick jumps high"
                : "the quick fox jumps high",
            result.Text
        );
        Assert.Empty(result.TokenTimings);
    }

    [Fact]
    public void Transducer_FallbackSeamsOnAPartOfTheTrailingContext()
    {
        var audio = Speech(20 * SampleRate);
        var cut = SherpaDecodeCoordinator.PlanChunks(audio, false)[0].OwnedEnd / (double)SampleRate;
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                // "can go" is heard whole after the cut.
                ? new SherpaDecodeChunk(
                    "we can go",
                    ["▁we", "▁can", "▁go"],
                    [(float)(cut - 0.5), (float)(cut + 0.05), (float)(cut + 0.2)],
                    [0.2f, 0.1f, 0.1f]
                )
                : new SherpaDecodeChunk("can continue")
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("we can continue", result.Text);
        Assert.Empty(result.TokenTimings);
    }

    [Theory]
    [InlineData(0.4f)]
    // Unknown length: it cannot be shown to be complete.
    [InlineData(0f)]
    public void Transducer_FallbackDropsATrailingWordTheTimedChunkHeardTruncated(float superDuration)
    {
        var audio = Speech(20 * SampleRate);
        var cut = SherpaDecodeCoordinator.PlanChunks(audio, false)[0].OwnedEnd / (double)SampleRate;
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                // "super" runs to the end of the chunk's audio, 0.5 s after the cut.
                ? new SherpaDecodeChunk(
                    "before super",
                    ["▁before", "▁super"],
                    [(float)(cut - 1.0), (float)(cut + 0.1)],
                    [0.25f, superDuration]
                )
                : new SherpaDecodeChunk("supercalifragilistic after")
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("before supercalifragilistic after", result.Text);
        Assert.Empty(result.TokenTimings);
    }

    [Fact]
    public void Transducer_StandaloneUnknownToken_KeepsTimingsAndReconcilesTheSeam()
    {
        var audio = Speech(20 * SampleRate);
        var chunks = SherpaDecodeCoordinator.PlanChunks(audio, false);
        var cut = chunks[0].OwnedEnd / (double)SampleRate;
        var laterStart = chunks[1].Start / (double)SampleRate;
        var index = 0;
        // As sherpa-onnx reports them: the text has no space before a separate marker, the tokens do.
        // The chunks read the shared audio differently, so joining the texts would repeat words.
        var coordinator = new SherpaDecodeCoordinator(_ => index++ == 0
            ? new SherpaDecodeChunk(
                "Johnson<unk> Johnson said chapter 20",
                [" Johnson", " ", "<unk>", " Johnson", " said", " chapter", " 20"],
                [1f, 1.5f, 1.5f, 1.8f, 2.3f, (float)(cut - 0.4), (float)(cut + 0.1)],
                [0.4f, 0.1f, 0.1f, 0.4f, 0.4f, 0.4f, 0.3f]
            )
            : new SherpaDecodeChunk(
                "chapters 3 to 5.",
                [" chapters", " 3", " to", " 5."],
                [
                    (float)(cut - 0.3 - laterStart),
                    (float)(cut + 0.1 - laterStart),
                    (float)(cut + 0.5 - laterStart),
                    (float)(cut + 0.9 - laterStart),
                ],
                [0.35f, 0.3f, 0.3f, 0.3f]
            )
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.EndsWith(" Johnson said chapter 3 to 5.", result.Text);
        Assert.NotEmpty(result.TokenTimings);
        AssertTimingsValid(result, audio);
    }

    [Theory]
    [InlineData("Johnson<unk> Johnson", "Johnson<unk> Johnson after", "before Johnson<unk> Johnson after")]
    // Restates only part of the words after the cut.
    [InlineData("Johnson<unk> Johnson", "Johnson<unk> Jensen", "before Johnson<unk> Jensen")]
    // The text kept the space.
    [InlineData("Johnson <unk> Johnson", "Johnson <unk> Johnson after", "before Johnson <unk> Johnson after")]
    public void Transducer_FallbackAfterAnUnknownToken_KeepsTheSharedPhraseOnce(
        string phrase,
        string untimedText,
        string expected
    )
    {
        var audio = Speech(20 * SampleRate);
        var cut = SherpaDecodeCoordinator.PlanChunks(audio, false)[0].OwnedEnd / (double)SampleRate;
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                ? new SherpaDecodeChunk(
                    "before " + phrase,
                    [" before", " Johnson", " ", "<unk>", " Johnson"],
                    [
                        (float)(cut - 1.0),
                        (float)(cut - 0.4),
                        (float)(cut + 0.05),
                        (float)(cut + 0.05),
                        (float)(cut + 0.15),
                    ],
                    [0.25f, 0.3f, 0.05f, 0.05f, 0.2f]
                )
                : new SherpaDecodeChunk(untimedText)
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        // The marker itself may be kept or removed.
        var withoutMarker = expected.Replace(" <unk>", "").Replace("<unk>", "");
        Assert.Contains(result.Text, new[] { expected, withoutMarker });
        Assert.Empty(result.TokenTimings);
    }

    [Fact]
    public void Transducer_TokensThatDoNotSpellTheText_FallBackToText()
    {
        var audio = Speech(20 * SampleRate);
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                ? new SherpaDecodeChunk("hello there", ["▁hello", "▁world"], [0.1f, 0.5f], [0.3f, 0.3f])
                : new SherpaDecodeChunk("general", ["▁general"], [1.0f], [0.3f])
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("hello there general", result.Text);
        Assert.Empty(result.TokenTimings);
    }

    [Fact]
    public void Transducer_UntimedFallback_BoundsOverlapRemovalToTheSharedAudio()
    {
        var audio = Speech(20 * SampleRate);
        var index = 0;
        // Without timings, a long repeated phrase is not the 1 s of shared audio.
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0
                ? new SherpaDecodeChunk("one two three four five six seven")
                : new SherpaDecodeChunk("one two three four five six seven eight")
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal(
            "one two three four five six seven one two three four five six seven eight",
            result.Text
        );
    }

    [Fact]
    public void Transducer_SilentLaterChunk_KeepsEarlierTimings()
    {
        var audio = Speech(20 * SampleRate);
        var words = new[] { new Word("hello", 1.0), new Word("world", 2.0) };
        // The later chunk really is silent, so its empty decode is not retried.
        var later = SherpaDecodeCoordinator.PlanChunks(audio, false)[1].Start;
        Array.Clear(audio, later, audio.Length - later);

        var result = DecodeTransducer(audio, words, _ => 0);

        Assert.Equal("hello world", result.Text);
        Assert.Equal(2, result.TokenTimings.Count);
        AssertTimingsValid(result, audio);
    }

    private static SherpaDecodeResult DecodeTransducer(
        float[] audio,
        Word[] words,
        Func<int, double> jitterForChunk
    )
    {
        var chunks = SherpaDecodeCoordinator.PlanChunks(audio, false);
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(samples =>
        {
            var chunkIndex = index++;
            var chunk = chunks[chunkIndex];
            Assert.Equal(chunk.End - chunk.Start, samples.Length);
            var start = chunk.Start / (double)SampleRate;
            var end = chunk.End / (double)SampleRate;
            var jitter = jitterForChunk(chunkIndex);
            // The decoder hears a word only when the chunk holds all of it.
            var heard = words
                .Where(word => word.Start >= start && word.Start + word.Duration <= end)
                .ToArray();
            var tokens = new List<string>();
            var starts = new List<float>();
            var durations = new List<float>();
            foreach (var word in heard)
            {
                var pieceDuration = word.Duration / word.Pieces;
                for (var piece = 0; piece < word.Pieces; piece++)
                {
                    var pieceLength = (word.Text.Length + word.Pieces - 1) / word.Pieces;
                    var text = word.Text.Substring(
                        Math.Min(word.Text.Length, piece * pieceLength),
                        Math.Min(pieceLength, Math.Max(0, word.Text.Length - piece * pieceLength))
                    );
                    tokens.Add(piece == 0 ? "▁" + text : text);
                    starts.Add((float)Math.Max(0, word.Start - start + jitter + piece * pieceDuration));
                    durations.Add((float)pieceDuration);
                }
            }

            return new SherpaDecodeChunk(
                string.Join(' ', heard.Select(word => word.Text)),
                [.. tokens],
                [.. starts],
                [.. durations]
            );
        });

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);
        Assert.Equal(chunks.Count, index);
        return result;
    }

    // What one chunk wrote, with each word's start relative to the cut and its duration.
    private static Func<double, SherpaDecodeChunk> Heard(string text, params (double Start, double Duration)[] times) =>
        cutInChunk => new SherpaDecodeChunk(
            text,
            [.. text.Split(' ').Select(word => "▁" + word)],
            [.. times.Select(time => (float)(cutInChunk + time.Start))],
            [.. times.Select(time => (float)time.Duration)]
        );

    private static (SherpaDecodeResult Result, float[] Audio) DecodeSeam(
        Func<double, SherpaDecodeChunk> earlier,
        Func<double, SherpaDecodeChunk> later
    )
    {
        var audio = Speech(20 * SampleRate);
        var chunks = SherpaDecodeCoordinator.PlanChunks(audio, false);
        var cut = chunks[0].OwnedEnd / (double)SampleRate;
        var index = 0;
        var coordinator = new SherpaDecodeCoordinator(_ =>
            index++ == 0 ? earlier(cut) : later(cut - chunks[1].Start / (double)SampleRate)
        );
        return (coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None), audio);
    }

    private static void AssertTimingsValid(SherpaDecodeResult result, float[] audio)
    {
        var duration = audio.Length / (double)SampleRate;
        VocabularyTokenTiming? previous = null;
        foreach (var timing in result.TokenTimings)
        {
            Assert.InRange(timing.StartSeconds, 0, duration);
            Assert.True(timing.EndSeconds > timing.StartSeconds);
            Assert.True(timing.EndSeconds <= duration);
            if (previous is not null)
                Assert.True(timing.StartSeconds >= previous.StartSeconds);
            previous = timing;
        }

        // The rescorer aligns token text against the transcript in order.
        var cursor = 0;
        foreach (var timing in result.TokenTimings)
        {
            var token = timing.Text.Replace('▁', ' ').Trim();
            var position = result.Text.IndexOf(token, cursor, StringComparison.Ordinal);
            Assert.True(position >= 0, $"token '{token}' not found after {cursor}");
            cursor = position + token.Length;
        }
    }

    // Low-level noise: no digital silence, so cuts are chosen by energy alone.
    [Fact]
    public void NormalizeLevel_RaisesAQuietChunkToTheTargetPeak()
    {
        var audio = Speech(10 * SampleRate);
        for (var i = 0; i < audio.Length; i++)
            audio[i] *= 0.1f;
        var original = (float[])audio.Clone();

        var normalized = SherpaDecodeCoordinator.NormalizeLevel(audio, SampleRate, 5 * SampleRate);

        Assert.Equal(4 * SampleRate, normalized.Length);
        Assert.Equal(SherpaDecodeCoordinator.TargetPeak, normalized.Max(Math.Abs), 5);
        Assert.Equal(normalized[0] / audio[SampleRate], normalized[^1] / audio[5 * SampleRate - 1], 4);
        Assert.Equal(original, audio);
    }

    [Fact]
    public void NormalizeLevel_CapsTheGainSoNearSilenceIsNotBlownUp()
    {
        var audio = Speech(2 * SampleRate);
        for (var i = 0; i < audio.Length; i++)
            audio[i] *= 0.001f;
        var peak = audio.Max(Math.Abs);

        var normalized = SherpaDecodeCoordinator.NormalizeLevel(audio, 0, audio.Length);

        Assert.Equal(peak * SherpaDecodeCoordinator.MaximumGain, normalized.Max(Math.Abs), 5);
    }

    [Fact]
    public void NormalizeLevel_PassesLoudAudioThroughUntouched()
    {
        var audio = Speech(2 * SampleRate);

        Assert.Same(audio, SherpaDecodeCoordinator.NormalizeLevel(audio, 0, audio.Length));
        Assert.Equal(audio[SampleRate..], SherpaDecodeCoordinator.NormalizeLevel(audio, SampleRate, audio.Length));
    }

    [Fact]
    public void Transducer_QuietSpeechReachesTheDecoderAtTheTargetPeak()
    {
        var audio = Speech(10 * SampleRate);
        for (var i = 0; i < audio.Length; i++)
            audio[i] *= 0.05f;
        float[]? seen = null;
        var coordinator = new SherpaDecodeCoordinator(samples =>
        {
            seen = samples;
            return new SherpaDecodeChunk("hi", ["▁hi"], [1f], [0.2f]);
        });

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("hi", result.Text);
        Assert.NotNull(seen);
        Assert.Equal(audio.Length, seen.Length);
        Assert.Equal(SherpaDecodeCoordinator.TargetPeak, seen.Max(Math.Abs), 5);
    }

    [Fact]
    public void Transducer_EmptyDecodeOfSpeech_IsRetriedAtHigherGainAndReported()
    {
        var audio = Speech(10 * SampleRate);
        var peaks = new List<float>();
        var warnings = new List<string>();
        var coordinator = new SherpaDecodeCoordinator(
            samples =>
            {
                peaks.Add(samples.Max(Math.Abs));
                return peaks.Count == 1
                    ? new SherpaDecodeChunk("", [])
                    : new SherpaDecodeChunk("found it", ["▁found", "▁it"], [1f, 2f], [0.3f, 0.3f]);
            },
            warnings.Add
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("found it", result.Text);
        Assert.Equal(2, result.TokenTimings.Count);
        Assert.Equal(2, peaks.Count);
        Assert.Equal(peaks[0] * SherpaDecodeCoordinator.RetryGain, peaks[1], 5);
        var warning = Assert.Single(warnings);
        Assert.Contains("0.0-10.0 s", warning);
        Assert.Contains("recovered", warning);
    }

    [Fact]
    public void Transducer_EmptyDecodeOfSpeechTwice_KeepsTheEmptyResultAndWarns()
    {
        var audio = Speech(20 * SampleRate);
        var calls = 0;
        var warnings = new List<string>();
        var coordinator = new SherpaDecodeCoordinator(
            _ => ++calls <= 2
                ? new SherpaDecodeChunk("", [])
                : new SherpaDecodeChunk("later words", ["▁later", "▁words"], [1f, 2f], [0.3f, 0.3f]),
            warnings.Add
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("later words", result.Text);
        Assert.Equal(3, calls);
        var warning = Assert.Single(warnings);
        Assert.Contains("lost", warning);
    }

    [Fact]
    public void Transducer_EmptyDecodeOfSilence_IsNotRetried()
    {
        var audio = new float[10 * SampleRate];
        var calls = 0;
        var warnings = new List<string>();
        var coordinator = new SherpaDecodeCoordinator(
            _ =>
            {
                calls++;
                return new SherpaDecodeChunk("", []);
            },
            warnings.Add
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("", result.Text);
        Assert.Equal(1, calls);
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("")]
    [InlineData("""{"text":"","lang":"en"}""")]
    [InlineData("""{"text":"  ","lang":"en"}""")]
    public void Canary_EmptyDecodeOfSpeech_IsRetriedAndReported(string emptyPayload)
    {
        var audio = Speech(10 * SampleRate);
        var calls = 0;
        var warnings = new List<string>();
        var coordinator = new SherpaDecodeCoordinator(
            _ => ++calls == 1
                ? new SherpaDecodeChunk(emptyPayload)
                : new SherpaDecodeChunk("""{"text":"second try","lang":"en"}"""),
            warnings.Add
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: true, CancellationToken.None);

        Assert.Equal("second try", result.Text);
        Assert.Equal("en", result.DetectedLanguage);
        Assert.Equal(2, calls);
        Assert.Contains("recovered", Assert.Single(warnings));
    }

    [Fact]
    public void Canary_EmptyJsonTwice_KeepsTheEmptyResultAndWarns()
    {
        var audio = Speech(10 * SampleRate);
        var calls = 0;
        var warnings = new List<string>();
        var coordinator = new SherpaDecodeCoordinator(
            _ =>
            {
                calls++;
                return new SherpaDecodeChunk("""{"text":"","lang":"en"}""");
            },
            warnings.Add
        );

        var result = coordinator.Decode(audio, parseCanaryPayload: true, CancellationToken.None);

        Assert.Equal("", result.Text);
        Assert.Equal("en", result.DetectedLanguage);
        Assert.Equal(2, calls);
        Assert.Contains("lost", Assert.Single(warnings));
    }

    private static float[] Speech(int sampleCount)
    {
        var random = new Random(1234);
        var audio = new float[sampleCount];
        for (var i = 0; i < audio.Length; i++)
            audio[i] = (float)(random.NextDouble() * 0.2 - 0.1) + 0.3f;
        return audio;
    }

    private sealed record Word(string Text, double Start, int Pieces = 1, double Duration = 0.25);
}
