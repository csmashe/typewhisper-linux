extern alias SherpaOnnx;

using SherpaOnnx::TypeWhisper.Plugin.SherpaOnnx;

namespace TypeWhisper.PluginSystem.Tests;

/// <summary>
///     A scripted decoder that leaves out words like Parakeet does: which ones depends on the stretch of
///     audio it is given.
/// </summary>
public sealed class SherpaOnnxMissingSpeechTests
{
    private const int SampleRate = SherpaDecodeCoordinator.SampleRate;
    private const double MaximumSeconds = SherpaDecodeCoordinator.ParakeetMaximumChunkSampleCount / (double)SampleRate;

    [Theory]
    [InlineData(18)] // One chunk.
    [InlineData(65)]
    public void WordsLeftOutPartwayThroughAChunk_AreRecovered(int seconds)
    {
        var recording = new Recording(seconds);
        // Nothing between 6 and 12 s, unless a stretch starts inside or shortly before it.
        var decodes = recording.Decode((start, _, word) => word.Start is < 6 or > 12 || start is > 1 and < 12);

        AssertComplete(recording, decodes);
    }

    [Theory]
    [InlineData(18)]
    [InlineData(65)]
    public void WordsLeftOutUpToTheEndOfAChunk_AreRecovered(int seconds)
    {
        var recording = new Recording(seconds);
        var decodes = recording.Decode((start, _, word) => start > 0 || word.Start < 8);

        AssertComplete(recording, decodes);
    }

    [Theory]
    [InlineData(18)]
    [InlineData(65)]
    public void AChunkWithoutAnyWords_IsRecovered(int seconds)
    {
        var recording = new Recording(seconds);
        var decodes = recording.Decode((start, end, _) => start > 0 || end < 13);

        AssertComplete(recording, decodes);
    }

    // The two readings of a word next to the gap can be timed several frames apart.
    [Theory]
    [InlineData(-0.3)]
    [InlineData(0.3)]
    public void WordsBesideAGap_AreNotRepeated(double jitter)
    {
        var recording = new Recording(18);
        var decodes = recording.Decode(
            (start, _, word) => word.Start is < 6 or > 12 || start > 0,
            (start, _) => start > 0 ? jitter : 0
        );

        AssertComplete(recording, decodes);
    }

    // Parakeet can give the last word before a gap no duration, so its end is only inferred.
    [Fact]
    public void AGapAfterAWordWithoutDuration_IsRecovered()
    {
        var recording = new Recording(18);
        var decodes = recording.Decode(
            (start, _, word) => word.Start is < 6 or > 12 || start > 0,
            duration: word => word.Start is > 5 and < 6 ? 0 : word.Duration
        );

        AssertComplete(recording, decodes);
        for (var i = 1; i < decodes.Result.TokenTimings.Count; i++)
            Assert.True(
                decodes.Result.TokenTimings[i - 1].EndSeconds <= decodes.Result.TokenTimings[i].StartSeconds + 1e-6
            );
    }

    [Theory]
    [InlineData(18)]
    [InlineData(65)]
    public void SoundWithoutWords_StaysEmptyAfterAFewDistinctAttempts(int seconds)
    {
        // Music from 6 to 12 s, as loud as the speech around it.
        var recording = new Recording(seconds, word => word.Start is < 6 or > 12);
        var decodes = recording.Decode((_, _, _) => true);

        AssertComplete(recording, decodes);
        Assert.InRange(decodes.Stretches.Count - recording.ChunkCount, 1, 4);
        Assert.Equal(decodes.Stretches.Count, decodes.Stretches.Distinct().Count());
    }

    // What Parakeet makes up from sound without words: several words within one frame, a few in many seconds,
    // or the same word over and over.
    [Theory]
    [InlineData(false, 7.0, 7.0, 7.0, 11.0, 11.0, 11.08)]
    [InlineData(false, 7.0, 11.0)]
    [InlineData(true, 6.5, 7.0, 7.5, 8.0, 8.5, 9.0, 9.5, 10.0, 10.5, 11.0, 11.5)]
    public void MadeUpWords_AreNotAdded(bool sameWord, params double[] times)
    {
        var recording = new Recording(18, word => word.Start is < 6 or > 12);
        var stretches = 0;
        var result = Parakeet(samples =>
        {
            var chunk = recording.DecodeStretch(samples, (_, _, _) => true);
            if (++stretches == 1)
                return chunk;
            var start = recording.StartOf(samples);
            var before = chunk.Timestamps!.Count(time => time + start < 6);
            string[] tokens =
                [.. chunk.Tokens![..before], .. times.Select((_, i) => sameWord ? "▁ha" : $"▁made{i}"), .. chunk.Tokens[before..]];
            return new SherpaDecodeChunk(
                string.Concat(tokens).Replace('▁', ' ').Trim(),
                tokens,
                [.. chunk.Timestamps![..before], .. times.Select(time => (float)(time - start)), .. chunk.Timestamps[before..]],
                [.. chunk.Durations![..before], .. times.Select(_ => 0.08f), .. chunk.Durations[before..]]
            );
        }).Decode(recording.Audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.True(stretches > 1);
        Assert.Equal(string.Join(' ', recording.Words.Select(word => word.Text)), result.Text);
    }

    // The last attempt gets the silent half of a stretch, and the decoder writes a word for it.
    [Fact]
    public void AWordHeardInSilence_IsNotAdded()
    {
        var recording = new Recording(8, word => word.Start < 1, quiet: (3, 8));
        var stretches = 0;
        var result = Parakeet(samples =>
            ++stretches < 5
                ? recording.DecodeStretch(samples, (_, _, _) => true)
                : new SherpaDecodeChunk("made", ["▁made"], [3f], [0.3f])
        ).Decode(recording.Audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal(5, stretches);
        Assert.Equal("w0 w1", result.Text);
    }

    // The stretch also holds sound, so its words are only made up where the recording is silent.
    [Theory]
    [InlineData(true)]
    [InlineData(false)] // No known words to compare the level with.
    public void OnlyWordsHeardInSilence_AreLeftOut(bool startKnown)
    {
        var recording = new Recording(8, word => word.Start < 1);
        Array.Clear(recording.Audio, 3 * SampleRate, 5 * SampleRate);
        var result = Parakeet(samples =>
        {
            var chunk = recording.DecodeStretch(samples, (_, _, _) => true);
            if (samples.Length == recording.Audio.Length)
                return startKnown ? chunk : new SherpaDecodeChunk("");
            return recording.StartOf(samples) > 0
                ? new SherpaDecodeChunk("")
                : new SherpaDecodeChunk(
                    chunk.Text + " real0 real1 made0 made1",
                    [.. chunk.Tokens!, "▁real0", "▁real1", "▁made0", "▁made1"],
                    [.. chunk.Timestamps!, 2f, 2.5f, 3.6f, 4.2f],
                    [.. chunk.Durations!, 0.3f, 0.3f, 0.3f, 0.3f]
                );
        }).Decode(recording.Audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("w0 w1 real0 real1", result.Text);
    }

    // sherpa writes an unknown token without a space before it.
    [Fact]
    public void ARecoveredWordAfterAnUnknownToken_StaysAttached()
    {
        var recording = new Recording(18);
        recording.Words[14] = recording.Words[14] with { Text = "John" };
        recording.Words[15] = recording.Words[15] with { Text = "<unk>son" };
        var result = Parakeet(samples =>
        {
            var chunk = recording.DecodeStretch(samples, (start, _, word) => word.Start is < 6 or > 12 || start > 0);
            return chunk with { Text = chunk.Text.Replace(" <unk>", "<unk>") };
        }).Decode(recording.Audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Contains(" w13 John'son w16 ", result.Text);
    }

    // The word before the gap has no duration and is said again inside it, and the retry hears only the second one.
    [Fact]
    public void ARepeatOfTheWordBeforeAGap_IsNotTakenForThatWord()
    {
        var recording = new Recording(18);
        recording.Words[18] = recording.Words[18] with { Text = recording.Words[11].Text };
        var decodes = recording.Decode(
            (start, _, word) => start == 0 ? word.Start is < 6 or > 12 : word != recording.Words[11],
            duration: word => word == recording.Words[11] ? 0 : word.Duration
        );

        AssertComplete(recording, decodes);
    }

    // Moving the known word behind it would push that word past the recording's end, which discards all timings.
    [Fact]
    public void AWordReachingPastTheNextKnownWord_IsLeftOut()
    {
        var recording = new Recording(18);
        recording.Words[35] = recording.Words[35] with { Duration = 0.4 };
        var result = Parakeet(samples =>
        {
            var start = recording.StartOf(samples);
            if (start == 0)
                return recording.DecodeStretch(samples, (_, _, word) => word.Start is < 11 or > 17.5);
            var chunk = recording.DecodeStretch(samples, (_, _, word) => word.Start < 17.5);
            return new SherpaDecodeChunk(
                chunk.Text + "x",
                [.. chunk.Tokens!, "x"],
                [.. chunk.Timestamps!, (float)(17.65 - start)],
                [.. chunk.Durations!, 0.08f]
            );
        }).Decode(recording.Audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal(
            string.Join(' ', recording.Words.Where((_, i) => i != 34).Select(word => word.Text)),
            result.Text
        );
        Assert.Equal(35, result.TokenTimings.Count);
    }

    [Fact]
    public void AnEmptyChunkInTheMiddle_IsTriedUpToItsEnd()
    {
        var recording = new Recording(76);
        // Silence that places the cuts so that the second chunk is almost as long as allowed.
        Array.Clear(recording.Audio, (int)(19.35 * SampleRate), SampleRate / 10);
        Array.Clear(recording.Audio, (int)(38.25 * SampleRate), SampleRate / 10);
        var chunks = SherpaDecodeCoordinator
            .PlanChunks(recording.Audio, false, SherpaDecodeCoordinator.ParakeetMaximumChunkSampleCount)
            .Select(chunk => (Start: chunk.Start / (double)SampleRate, End: chunk.End / (double)SampleRate))
            .ToList();
        Assert.InRange(chunks[1].End - chunks[1].Start, MaximumSeconds - 0.2, MaximumSeconds);
        var decodes = recording.Decode(
            (start, end, _) => chunks.IndexOf((start, end)) is var i && i >= 0 ? i != 1 : end >= chunks[1].End
        );

        // From 20.6 s, which is where the first stretch that reaches the end starts.
        Assert.EndsWith(string.Join(' ', recording.Words[41..].Select(word => word.Text)), decodes.Result.Text);
    }

    // The whole recording is one stretch, so only its two halves are left to try.
    [Fact]
    public void WordsWhereAStretchIsHalved_AreRecovered()
    {
        var recording = new Recording(10);
        var decodes = recording.Decode((start, end, _) => end - start < 9);

        AssertComplete(recording, decodes);
    }

    [Fact]
    public void ShortPhrasesFarApartInAGap_AreRecovered()
    {
        var recording = new Recording(18, word => word.Start is < 3 or > 15, quiet: (3, 15));
        var decodes = recording.Decode((start, end, word) => word.Start is < 2 or > 16 || end - start < 17);

        AssertComplete(recording, decodes);
    }

    [Fact]
    public void NoStretchIsLongerThanAChunk_SoCancelNeverWaitsLonger()
    {
        var recording = new Recording(65);
        var decodes = recording.Decode((_, _, _) => false);

        Assert.Empty(decodes.Result.Text);
        Assert.All(decodes.Stretches, stretch => Assert.InRange(stretch.End - stretch.Start, 0.1, MaximumSeconds + 1e-6));
    }

    [Theory]
    [InlineData(18)]
    [InlineData(65)]
    public void PausesAndCompleteRecordings_NeedNoExtraDecode(int seconds)
    {
        // Room noise 26 dB below the speech from 6 to 12 s.
        var recording = new Recording(seconds, word => word.Start is < 6 or > 12, quiet: (6, 12.5));
        var decodes = recording.Decode((_, _, _) => true);

        AssertComplete(recording, decodes);
        Assert.Equal(recording.ChunkCount, decodes.Stretches.Count);
    }

    [Fact]
    public void Cancellation_StopsBeforeTheNextAttempt()
    {
        var recording = new Recording(18);
        using var cts = new CancellationTokenSource();
        var calls = 0;
        var coordinator = Parakeet(samples =>
        {
            // ReSharper disable once AccessToDisposedClosure -- runs synchronously inside Decode below.
            if (++calls == 2)
                cts.Cancel();
            return recording.DecodeStretch(samples, (_, _, word) => word.Start < 6);
        });

        Assert.ThrowsAny<OperationCanceledException>(() => coordinator.Decode(recording.Audio, false, cts.Token));
        Assert.Equal(2, calls);
    }

    // The limits of the other models were not measured with this decoding.
    [Fact]
    public void OnlyTheMeasuredParakeetModels_UseIt()
    {
        Assert.Equal(
            ["parakeet-ultra-0.6b", "parakeet-tdt-0.6b"],
            SherpaOnnxPlugin.DefaultModelsForTests.Where(model => model.RecoverMissingSpeech).Select(model => model.Id)
        );

        var recording = new Recording(18);
        var stretches = 0;
        _ = new SherpaDecodeCoordinator(samples =>
        {
            stretches++;
            Assert.InRange(samples.Length, 1, SherpaDecodeCoordinator.MaximumChunkSampleCount);
            return recording.DecodeStretch(samples, (_, _, word) => word.Start is < 4 or > 14);
        }).Decode(recording.Audio, parseCanaryPayload: false, CancellationToken.None);
        Assert.Equal(2, stretches);
    }

    private static SherpaDecodeCoordinator Parakeet(SherpaDecodeDelegate decode) =>
        new(decode, recoverMissingSpeech: true);

    private static void AssertComplete(Recording recording, Decodes decodes)
    {
        Assert.Equal(string.Join(' ', recording.Words.Select(word => word.Text)), decodes.Result.Text);
        Assert.Equal(recording.Words.Length, decodes.Result.TokenTimings.Count);
        var previous = 0.0;
        foreach (var timing in decodes.Result.TokenTimings)
        {
            Assert.True(timing.StartSeconds >= previous);
            Assert.InRange(timing.EndSeconds, timing.StartSeconds + 1e-9, recording.Seconds);
            previous = timing.StartSeconds;
        }
    }

    private sealed record Word(string Text, double Start, double Duration);

    private sealed record Decodes(SherpaDecodeResult Result, List<(double Start, double End)> Stretches);

    // A word every 0.5 s over noise; every sample is distinct, so the decoder can tell where a stretch starts.
    private sealed class Recording
    {
        internal Recording(int seconds, Func<Word, bool>? spoken = null, (double Start, double End)? quiet = null)
        {
            Seconds = seconds;
            Words =
            [
                .. Enumerable
                    .Range(0, seconds * 2)
                    .Select(i => new Word($"w{i}", i * 0.5 + 0.1, 0.3))
                    .Where(word => spoken?.Invoke(word) ?? true),
            ];
            var random = new Random(4321);
            Audio = new float[seconds * SampleRate];
            for (var i = 0; i < Audio.Length; i++)
            {
                var isQuiet = quiet is var (start, end) && i >= start * SampleRate && i < end * SampleRate;
                Audio[i] = (float)(random.NextDouble() - 0.5) * (isQuiet ? 0.05f : 1f);
            }

            ChunkCount = SherpaDecodeCoordinator
                .PlanChunks(Audio, false, SherpaDecodeCoordinator.ParakeetMaximumChunkSampleCount)
                .Count;
        }

        internal int Seconds { get; }
        internal Word[] Words { get; }
        internal float[] Audio { get; }
        internal int ChunkCount { get; }

        internal Decodes Decode(
            Func<double, double, Word, bool> hears,
            Func<double, double, double>? jitter = null,
            Func<Word, double>? duration = null
        )
        {
            var stretches = new List<(double, double)>();
            var result = Parakeet(samples =>
            {
                var start = StartOf(samples);
                stretches.Add((start, start + samples.Length / (double)SampleRate));
                return DecodeStretch(samples, hears, jitter, duration);
            }).Decode(Audio, parseCanaryPayload: false, CancellationToken.None);
            return new Decodes(result, stretches);
        }

        internal SherpaDecodeChunk DecodeStretch(
            float[] samples,
            Func<double, double, Word, bool> hears,
            Func<double, double, double>? jitter = null,
            Func<Word, double>? duration = null
        )
        {
            var start = StartOf(samples);
            var end = start + samples.Length / (double)SampleRate;
            var shift = jitter?.Invoke(start, end) ?? 0;
            var heard = Words
                .Where(word => word.Start >= start && word.Start + word.Duration <= end && hears(start, end, word))
                .ToArray();
            return new SherpaDecodeChunk(
                string.Join(' ', heard.Select(word => word.Text)),
                [.. heard.Select(word => "▁" + word.Text)],
                [.. heard.Select(word => (float)Math.Max(0, word.Start - start + shift))],
                [.. heard.Select(word => (float)(duration?.Invoke(word) ?? word.Duration))]
            );
        }

        internal double StartOf(float[] samples)
        {
            var index = Audio.AsSpan().IndexOf(samples.AsSpan(0, 16));
            // The retry at a higher gain changes the samples, not the stretch.
            for (var i = 0; index < 0 && i + samples.Length <= Audio.Length; i++)
                if (Math.Abs(Audio[i] * SherpaDecodeCoordinator.RetryGain - samples[0]) < 1e-6
                    && Math.Abs(Audio[i + 1] * SherpaDecodeCoordinator.RetryGain - samples[1]) < 1e-6)
                    index = i;
            Assert.True(index >= 0);
            return index / (double)SampleRate;
        }
    }
}
