extern alias Nemotron;
using Nemotron::TypeWhisper.Plugin.NemotronDiarization;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class NemotronMelFrontendTests
{
    // 8037 samples of a 440 Hz tone plus a slow chirp, as fed to Transformers' NemotronAsrStreamingFeatureExtractor.
    private static float[] Signal() =>
        Enumerable
            .Range(0, 8037)
            .Select(i =>
                (float)(
                    0.3 * Math.Sin(2 * Math.PI * 440 * i / 16000)
                    + 0.1 * Math.Sin(2 * Math.PI * (200 + i * 0.25) * i / 16000)
                )
            )
            .ToArray();

    [Theory]
    // Reference values from transformers 5.22 (NemotronAsrStreamingFeatureExtractor of the pinned model revision),
    // as upstream TypeWhisper recorded them.
    [InlineData(0, 0, -8.143281936645508)]
    [InlineData(0, 10, -5.602939605712891)]
    [InlineData(1, 5, -9.229955673217773)]
    [InlineData(10, 20, -3.043684720993042)]
    [InlineData(25, 40, -16.49064826965332)]
    [InlineData(30, 64, -16.62253189086914)]
    [InlineData(49, 127, -16.635066986083984)]
    [InlineData(50, 0, 0)]
    public void MatchesTheTransformersFeatureExtractor(int frame, int mel, double expected)
    {
        var features = MelFrontend.Compute(Signal());

        Assert.Equal(51 * MelFrontend.Mels, features.Length);
        Assert.Equal(expected, features[frame * MelFrontend.Mels + mel], 3);
    }

    [Fact]
    public void FramesComputedInPiecesEqualTheWholeRecording()
    {
        var audio = Signal();
        var whole = MelFrontend.Compute(audio);
        var pieces = new List<float>();
        foreach (var (first, count) in new[] { (0, 7), (7, 30), (37, 14) })
        {
            var buffer = new float[count * MelFrontend.Mels];
            MelFrontend.ComputeFrames(audio, first, count, buffer);
            pieces.AddRange(buffer);
        }

        Assert.Equal(whole, pieces.ToArray());
    }

    [Fact]
    public void FramesPastTheAudioAreZeroAndSilenceIsTheLogGuard()
    {
        Assert.Equal(1, MelFrontend.FrameCount(0));
        Assert.Equal(0, MelFrontend.ValidFrameCount(159));
        Assert.Equal(2, MelFrontend.FrameCount(160));

        var buffer = new float[10 * MelFrontend.Mels];
        MelFrontend.ComputeFrames(new float[1600], 5, 10, buffer);
        // Frames 5 to 9 hold silence, 10 to 14 lie past the 10 valid frames.
        Assert.All(buffer[..(5 * MelFrontend.Mels)], value => Assert.Equal(MathF.Log(MathF.Pow(2, -24)), value, 4));
        Assert.All(buffer[(5 * MelFrontend.Mels)..], value => Assert.Equal(0f, value));
    }

    [Fact]
    public void SlaneyMelScaleIsLinearBelowOneKilohertzAndLogarithmicAbove()
    {
        Assert.Equal(15, MelFrontend.HzToMel(1000), 9);
        Assert.Equal(3, MelFrontend.HzToMel(200), 9);
        Assert.Equal(4000, MelFrontend.MelToHz(MelFrontend.HzToMel(4000)), 6);
    }
}

public sealed class NemotronSpeakerTurnsTests
{
    private static float[] Probabilities(int frames, params (int Speaker, int From, int To, float Value)[] active)
    {
        var probabilities = new float[frames * 8];
        foreach (var (speaker, from, to, value) in active)
        {
            for (var f = from; f < to; f++)
            {
                probabilities[f * 8 + speaker] = value;
            }
        }

        return probabilities;
    }

    [Fact]
    public void SpeakersAreNamedInTheOrderTheyFirstSpeak()
    {
        var turns = SpeakerTurns.FromProbabilities(
            Probabilities(300, (5, 100, 150, 0.9f), (2, 10, 60, 0.7f), (5, 200, 260, 0.8f))
        );

        Assert.Equal(["S1", "S2", "S2"], turns.Select(turn => turn.SpeakerLabel));
        Assert.Equal([(0.1, 0.6), (1.0, 1.5), (2.0, 2.6)], turns.Select(turn => (turn.Start, turn.End)));
        Assert.Equal(0.7, turns[0].Confidence!.Value, 3);
    }

    [Fact]
    public void ShortTurnsAndProbabilitiesAtTheThresholdAreDropped()
    {
        var turns = SpeakerTurns.FromProbabilities(
            Probabilities(100, (0, 0, 19, 0.9f), (1, 20, 40, 0.9f), (2, 50, 90, 0.5f), (3, 80, 100, 0.6f))
        );

        // 0.19 s is too short; 0.2 s is kept; exactly 0.5 is not active; a turn may end with the audio.
        Assert.Equal(
            [("S1", 0.2, 0.4), ("S2", 0.8, 1.0)],
            turns.Select(turn => (turn.SpeakerLabel, turn.Start, turn.End))
        );
    }

    [Fact]
    public void OverlappingSpeakersKeepTheirOwnTurns()
    {
        var turns = SpeakerTurns.FromProbabilities(Probabilities(100, (0, 0, 80, 0.9f), (1, 40, 100, 0.9f)));

        Assert.Equal(
            [("S1", 0.0, 0.8), ("S2", 0.4, 1.0)],
            turns.Select(turn => (turn.SpeakerLabel, turn.Start, turn.End))
        );
        Assert.Empty(SpeakerTurns.FromProbabilities(new float[800]));
    }
}

public sealed class NemotronStreamingDiarizerTests
{
    private const int Hidden = NemotronStreamingDiarizer.Hidden;
    private const int Speakers = NemotronStreamingDiarizer.Speakers;
    private static readonly NemotronProfile s_small = new("small", 4, 1, 6, 16, 4);

    // Two "voices" taking turns every 1.5 s: a low and a high tone.
    private static float[] Conversation(double seconds) =>
        Enumerable
            .Range(0, (int)(seconds * 16000))
            .Select(i => (float)(0.4 * Math.Sin(2 * Math.PI * (i / 24000 % 2 == 0 ? 300 : 2500) * i / 16000)))
            .ToArray();

    [Theory]
    [InlineData(0.5)]
    [InlineData(3.0)]
    [InlineData(12.37)]
    public void ReturnsOneProbabilityRowPerTenMillisecondFrame(double seconds)
    {
        var audio = Conversation(seconds);
        var probabilities = new NemotronStreamingDiarizer(new FakeStep(), NemotronProfile.Fast32).Run(
            audio,
            null,
            CancellationToken.None
        );

        Assert.Equal(MelFrontend.ValidFrameCount(audio.Length) * Speakers, probabilities.Length);
        Assert.All(probabilities, p => Assert.InRange(p, 0f, 1f));
    }

    // 3040 samples carry 19 frames (0.19 s), too short for a turn, plus the zero frame; 3200 carry 20.
    [Theory]
    [InlineData(3040, 0)]
    [InlineData(3200, 1)]
    public void TheZeroFrameNeverLengthensATurn(int samples, int turns)
    {
        var probabilities = new NemotronStreamingDiarizer(new SpeakingStep(0), NemotronProfile.Fast32).Run(
            new float[samples],
            null,
            CancellationToken.None
        );

        Assert.Equal(MelFrontend.ValidFrameCount(samples) * Speakers, probabilities.Length);
        Assert.Equal(turns, SpeakerTurns.FromProbabilities(probabilities).Count);
    }

    [Fact]
    public void FifoMovesToTheSpeakerCacheInUpdatePeriods()
    {
        var step = new FakeStep();
        var diarizer = new NemotronStreamingDiarizer(step, s_small);

        // 63 * 160 samples give 64 mel frames, 8 encoder frames: two chunks of 4.
        diarizer.Run(new float[63 * 160], null, CancellationToken.None);

        // The first chunk fills the FIFO (4 <= 6); the second overflows it, so one update period moves to the cache.
        Assert.Equal([0, 4], step.Calls.Select(call => call.CachedFrames));
        Assert.Equal((4, 4, false), diarizer.LastState);
    }

    [Fact]
    public void FullSpeakerCacheIsCompressedToItsLength()
    {
        var step = new FakeStep();
        var diarizer = new NemotronStreamingDiarizer(step, s_small);

        diarizer.Run(Conversation(8), null, CancellationToken.None);

        var (cache, fifo, compressed) = diarizer.LastState;
        Assert.Equal(16, cache);
        Assert.True(compressed);
        Assert.InRange(fifo, 0, 6);
        // Never more cached frames than the cache plus the FIFO.
        Assert.All(step.Calls, call => Assert.InRange(call.CachedFrames, 0, 16 + 6));
    }

    [Fact]
    public void ReportsProgressUpToOneAndStopsWhenCancelled()
    {
        var reports = new List<double>();
        new NemotronStreamingDiarizer(new FakeStep(), NemotronProfile.Fast32).Run(
            Conversation(10),
            new Recorder(reports),
            CancellationToken.None
        );
        Assert.Equal(1, reports[^1]);
        Assert.Equal(reports.Order(), reports);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            new NemotronStreamingDiarizer(new FakeStep(), NemotronProfile.Fast32).Run(
                Conversation(10),
                null,
                cancelled.Token
            )
        );
    }

    [Fact]
    public void ProfilesMatchTheModelCardAndFluidAudio()
    {
        Assert.Equal(new NemotronProfile("fast32", 32, 4, 40, 264, 40), NemotronProfile.Fast32);
        Assert.Equal(new NemotronProfile("offline", 340, 40, 40, 264, 300), NemotronProfile.Offline);
        Assert.Null(NemotronProfile.Find("other"));
    }

    // A stand-in for the graph: cached frames speak through their embeddings, new frames through their features.
    private sealed class FakeStep : INemotronStep
    {
        internal List<(int MelFrames, int CachedFrames, int MaskLength)> Calls { get; } = [];

        public NemotronStepOutput Run(
            float[] features,
            int melFrames,
            float[] cached,
            int cachedFrames,
            long[] mask,
            CancellationToken cancellationToken
        )
        {
            Calls.Add((melFrames, cachedFrames, mask.Length));
            Assert.Equal(melFrames * MelFrontend.Mels, features.Length);
            Assert.Equal(cachedFrames * Hidden, cached.Length);
            var step = (melFrames + 7) / 8;
            Assert.Equal(cachedFrames + step, mask.Length);
            var total = cachedFrames + step;
            var logits = new float[total * 8 * Speakers];
            for (var f = 0; f < total; f++)
            {
                for (var k = 0; k < 8; k++)
                {
                    for (var s = 0; s < Speakers; s++)
                    {
                        logits[(f * 8 + k) * Speakers + s] =
                            f < cachedFrames
                                ? cached[f * Hidden + s] * 10
                                : Feature(features, (f - cachedFrames) * 8 + k, melFrames, s);
                    }
                }
            }

            var embeds = new float[step * Hidden];
            for (var j = 0; j < step; j++)
            {
                for (var s = 0; s < Speakers; s++)
                {
                    embeds[j * Hidden + s] = Feature(features, j * 8, melFrames, s) / 10;
                }
            }

            return new NemotronStepOutput(logits, embeds, Enumerable.Repeat(0.25f, Hidden).ToArray());
        }

        // Speaker s follows the energy of mel band 16 s. Mel frames past the input count as zero, as the encoder pads them.
        private static float Feature(float[] features, int melFrame, int melFrames, int speaker) =>
            ((melFrame < melFrames ? features[melFrame * MelFrontend.Mels + speaker * 16] : 0) + 6) / 2;
    }

    // One speaker speaks in every frame, padding included.
    private sealed class SpeakingStep(int speaker) : INemotronStep
    {
        public NemotronStepOutput Run(
            float[] features,
            int melFrames,
            float[] cached,
            int cachedFrames,
            long[] mask,
            CancellationToken cancellationToken
        )
        {
            var step = (melFrames + 7) / 8;
            var logits = new float[(cachedFrames + step) * 8 * Speakers];
            for (var row = 0; row < logits.Length / Speakers; row++)
            {
                logits[row * Speakers + speaker] = 6f;
            }

            return new NemotronStepOutput(logits, new float[step * Hidden], new float[Hidden]);
        }
    }

    private sealed class Recorder(List<double> reports) : IProgress<double>
    {
        public void Report(double value) => reports.Add(value);
    }
}
