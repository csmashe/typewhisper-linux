using System.Text;
using System.Text.Json;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;

namespace TypeWhisper.Plugin.SherpaOnnx;

internal sealed record SherpaDecodeChunk(
    string Text,
    string[]? Tokens = null,
    float[]? Timestamps = null,
    float[]? Durations = null
);

internal delegate SherpaDecodeChunk SherpaDecodeDelegate(float[] audioSamples);

internal readonly record struct SherpaDecodeResult(
    string Text,
    string? DetectedLanguage,
    IReadOnlyList<VocabularyTokenTiming> TokenTimings
);

// Samples [Start, End) are decoded; the chunk contributes words that start in
// [OwnedStart, OwnedEnd). Owned ranges tile the recording without gaps.
internal readonly record struct SherpaChunkWindow(int Start, int End, int OwnedStart, int OwnedEnd);

internal sealed partial class SherpaDecodeCoordinator
{
    internal const int SampleRate = 16000;
    internal const int MaximumChunkDurationSeconds = 15;
    internal const int MaximumChunkSampleCount = SampleRate * MaximumChunkDurationSeconds;

    // Parakeet leaves out less with more context, but the longer the chunk, the more Parakeet TDT drifts from
    // German or French into English. sherpa-onnx can't be interrupted, so Cancel also waits for one chunk.
    internal const int ParakeetMaximumChunkSampleCount = SampleRate * 20;

    // Decoded on each side of a transducer cut so the boundary word has acoustic
    // context in both chunks. Canary chunks do not overlap.
    private const int BoundaryContextMilliseconds = 500;
    internal const int BoundaryContextSampleCount =
        SampleRate * BoundaryContextMilliseconds / 1000;

    // Measured on real dictation: the two chunks time a shared word up to 0.44 s apart
    // (the earlier one early, the later one late), so seams pair words by sequence and
    // use this only to rule out pairing distant repeats.
    private const double MaximumSeamShiftSeconds = 0.5;

    // One Parakeet encoder frame: a word this close to a chunk's edge may be cut off.
    private const double EdgeFrameSeconds = 0.08;

    // Two frames of the drift between the chunks' timings.
    private const double SeamDriftSeconds = 0.16;

    // Less overlap than this between two words is rounding: they only touch.
    private const double TouchingSeconds = 0.02;

    // Shorter alike words are often two different ones ("for four", "Reed read"). Every word that real speech
    // needed this for was longer ("production", "chemical", "Procter").
    private const int MinimumLoneRespelledLength = 7;

    private const int BoundarySearchDurationSeconds = 2;
    private const int BoundarySearchSampleCount = SampleRate * BoundarySearchDurationSeconds;
    // Matches upstream's Canary cut: a 100 ms window finds a pause between words
    // rather than a stop-consonant gap inside one.
    private const int EnergyWindowMilliseconds = 100;
    private const int EnergyWindowSampleCount = SampleRate * EnergyWindowMilliseconds / 1000;
    private const int EnergySearchStrideMilliseconds = 10;
    private const int EnergySearchStrideSampleCount =
        SampleRate * EnergySearchStrideMilliseconds / 1000;

    // The untimed fallback only removes text the 1 s of shared audio can hold.
    private const int MaximumFallbackOverlapWords = 6;

    // Parakeet's int8 export decodes some 12-15 s chunks of quiet speech (peak near
    // -30 dBFS) to nothing, and which chunks fail shifts with small gain changes.
    // Raising quiet chunks to this peak avoided every such loss on 126 real chunks.
    internal const float TargetPeak = 0.3f;
    internal const float MaximumGain = 20f;
    // Above this a chunk is not silence, so an empty decode is retried once. Room
    // noise passes too (real speech sits as low as -57 dBFS RMS, so no level gate
    // separates them); that costs one extra decode, nothing more.
    private const float NotSilentRmsThreshold = 0.005f;
    internal const float RetryGain = 1.5f;

    // Qwen3-ASR decodes windows independently, so they do not overlap; each also has to fit the
    // recognizer's 512-token budget together with its text.
    private const int QwenMaximumChunkDurationSeconds = 10;
    internal const int QwenMaximumChunkSampleCount = SampleRate * QwenMaximumChunkDurationSeconds;

    // The 1.7B export drops whole windows of quiet speech that it decodes at this peak.
    internal const float QwenTargetPeak = 0.707f;

    private readonly SherpaDecodeDelegate _decode;
    private readonly Action<string>? _warn;
    private readonly int _maximumChunkSampleCount;
    private readonly bool _recoverMissingSpeech;

    internal SherpaDecodeCoordinator(
        SherpaDecodeDelegate decode,
        Action<string>? warn = null,
        bool recoverMissingSpeech = false
    )
    {
        ArgumentNullException.ThrowIfNull(decode);
        _decode = decode;
        _warn = warn;
        _recoverMissingSpeech = recoverMissingSpeech;
        _maximumChunkSampleCount = recoverMissingSpeech ? ParakeetMaximumChunkSampleCount : MaximumChunkSampleCount;
    }

    internal SherpaDecodeResult Decode(
        float[] audioSamples,
        bool parseCanaryPayload,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(audioSamples);
        ct.ThrowIfCancellationRequested();

        var result = parseCanaryPayload
            ? DecodeCanary(audioSamples, ct)
            : DecodeTransducer(audioSamples, ct);

        // Do not publish a completed aggregate after cancellation raced the final
        // chunk's parsing/stitching work.
        ct.ThrowIfCancellationRequested();
        // After stitching: of two copies of a word, the seams keep the one with a marker.
        return result with
        {
            Text = UnknownTokens.Remove(result.Text),
            TokenTimings = UnknownTokens.Remove(result.TokenTimings),
        };
    }

    internal static IReadOnlyList<SherpaChunkWindow> PlanChunks(
        float[] audioSamples,
        bool parseCanaryPayload,
        int maximumChunkSampleCount = MaximumChunkSampleCount
    ) => CreateChunks(audioSamples, parseCanaryPayload, maximumChunkSampleCount, CancellationToken.None).ToArray();

    private SherpaDecodeResult DecodeCanary(float[] audioSamples, CancellationToken ct)
    {
        // Chunks do not overlap, so a word repeated across a cut is never matched away.
        var parts = new List<string>();
        string? detectedLanguage = null;
        foreach (var chunk in CreateChunks(audioSamples, parseCanaryPayload: true, _maximumChunkSampleCount, ct))
        {
            var decoded = DecodeChunk(audioSamples, chunk, parseCanaryPayload: true, ct);
            var result = ParseCanaryResult(decoded.Text);
            if (result.Text.Length > 0)
                parts.Add(result.Text);
            detectedLanguage ??= result.DetectedLanguage;
        }

        return new SherpaDecodeResult(string.Join(' ', parts), detectedLanguage, []);
    }

    /// <summary>Decodes Qwen3-ASR windows in order and joins their text; no token timings.</summary>
    internal SherpaDecodeResult DecodeQwen(float[] audioSamples, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(audioSamples);
        var parts = new List<string>();
        // ReSharper disable once LoopCanBeConvertedToQuery -- each pass runs a native decode and its cancellation checks; a query would hide that.
        foreach (var chunk in CreateChunks(audioSamples, 0, QwenMaximumChunkSampleCount, ct))
        {
            if (!audioSamples.AsSpan(chunk.Start, chunk.End - chunk.Start).ContainsAnyExcept(0f))
                continue;
            var text = DecodeChunk(audioSamples, chunk, parseCanaryPayload: false, ct, QwenTargetPeak).Text;
            // A window may continue generating unrelated text after the end token.
            var end = text.IndexOf("<|endoftext|>", StringComparison.Ordinal);
            text = (end < 0 ? text : text[..end]).Trim();
            if (text.Length > 0)
                parts.Add(text);
        }

        ct.ThrowIfCancellationRequested();
        return new SherpaDecodeResult(JoinWindows(parts), null, []);
    }

    // Chinese and Japanese write no spaces between words, so a cut between two of their
    // characters must not add one.
    internal static string JoinWindows(IReadOnlyList<string> parts)
    {
        var joined = new StringBuilder();
        foreach (var part in parts)
        {
            if (joined.Length > 0 && !(IsUnspacedScript(joined[^1]) && IsUnspacedScript(part[0])))
                joined.Append(' ');
            joined.Append(part);
        }

        return joined.ToString();
    }

    private static bool IsUnspacedScript(char c) =>
        c is >= '\u3000' and <= '\u30FF' // CJK punctuation, Hiragana, Katakana
            or >= '\u3400' and <= '\u4DBF' // CJK Extension A
            or >= '\u4E00' and <= '\u9FFF' // CJK Unified Ideographs
            or >= '\uF900' and <= '\uFAFF' // CJK Compatibility Ideographs
            or >= '\uFF00' and <= '\uFFEF'; // Full-width forms

    private SherpaDecodeResult DecodeTransducer(float[] audioSamples, CancellationToken ct)
    {
        if (audioSamples.Length <= _maximumChunkSampleCount)
        {
            // A single chunk is the whole recording: keep sherpa's text verbatim unless
            // recovery adds words, and its times need no offset.
            var recording = new SherpaChunkWindow(0, audioSamples.Length, 0, audioSamples.Length);
            var whole = DecodeChunk(audioSamples, recording, parseCanaryPayload: false, ct);
            if (_recoverMissingSpeech && TryCreateTimedWords(whole, whole.Text.Trim(), recording) is { } wholeWords)
            {
                var count = wholeWords.Count;
                RecoverMissingSpeech(audioSamples, recording, wholeWords, ct);
                if (wholeWords.Count > count)
                    return CreateResult(wholeWords, audioSamples);
            }

            IReadOnlyList<VocabularyTokenTiming> timings =
                whole.Tokens is not null && whole.Timestamps is not null
                    ? TranscriptionTokenTimings.Create(
                        whole.Tokens,
                        whole.Timestamps,
                        whole.Durations,
                        audioSamples.Length / (double)SampleRate
                    )
                    : [];
            return new SherpaDecodeResult(whole.Text.Trim(), null, timings);
        }

        // Each seam is reconciled from both chunks' words in the shared audio. Once any
        // chunk lacks usable timings, the rest is joined as text and publishes none.
        var words = new List<TimedWord>();
        SherpaChunkWindow? previous = null;
        string? untimedText = null;
        foreach (var chunk in CreateChunks(audioSamples, parseCanaryPayload: false, _maximumChunkSampleCount, ct))
        {
            var decoded = DecodeChunk(audioSamples, chunk, parseCanaryPayload: false, ct);
            var text = decoded.Text.Trim();
            if (untimedText is null)
            {
                var chunkWords = TryCreateTimedWords(decoded, text, chunk);
                if (chunkWords is not null)
                {
                    if (_recoverMissingSpeech)
                        RecoverMissingSpeech(audioSamples, chunk, chunkWords, ct);
                    if (previous is { } earlier)
                        MergeSeam(words, chunkWords, earlier, chunk);
                    else
                        words.AddRange(chunkWords);
                    previous = chunk;
                    continue;
                }

                untimedText = previous is { } last ? SeedUntimedText(words, last, text) : string.Empty;
            }

            untimedText = StitchTokenOverlap(untimedText, text);
        }

        return untimedText is not null
            ? new SherpaDecodeResult(untimedText, null, [])
            : CreateResult(words, audioSamples);
    }

    private static SherpaDecodeResult CreateResult(List<TimedWord> words, float[] audioSamples)
    {
        var tokenTimings = KeepStartsInOrder(words.SelectMany(word => word.Tokens));
        return new SherpaDecodeResult(
            SpellAsText(words),
            null,
            AreOrdered(tokenTimings, audioSamples.Length / (double)SampleRate) ? tokenTimings : []
        );
    }

    private SherpaDecodeChunk DecodeChunk(
        float[] audioSamples,
        SherpaChunkWindow chunk,
        bool parseCanaryPayload,
        CancellationToken ct,
        float targetPeak = TargetPeak
    )
    {
        // sherpa-onnx exposes only a synchronous Decode call. These
        // checkpoints cannot interrupt that call, but chunking bounds normal
        // uncancellable work and stops before the next native invocation.
        ct.ThrowIfCancellationRequested();
        var samples = NormalizeLevel(audioSamples, chunk.Start, chunk.End, targetPeak);
        var decoded = _decode(samples);
        ct.ThrowIfCancellationRequested();
        if (!IsEmpty(decoded, parseCanaryPayload) || Rms(samples) < NotSilentRmsThreshold)
            return decoded;

        // Audible level but no tokens: the failure is specific to the exact sample
        // values, so a different gain usually decodes the same chunk.
        var retried = _decode(Scale(samples, RetryGain));
        ct.ThrowIfCancellationRequested();
        var seconds = $"{chunk.Start / (double)SampleRate:F1}-{chunk.End / (double)SampleRate:F1} s";
        if (IsEmpty(retried, parseCanaryPayload))
        {
            _warn?.Invoke($"[SherpaOnnx] Chunk {seconds} is not silent but decoded to nothing twice; any words in it are lost.");
            return decoded;
        }

        _warn?.Invoke($"[SherpaOnnx] Chunk {seconds} decoded to nothing at first; the retry at {RetryGain:F1}x gain recovered it.");
        return retried;
    }

    // Canary reports an empty chunk as JSON with an empty "text", not as empty text.
    private static bool IsEmpty(SherpaDecodeChunk decoded, bool parseCanaryPayload) =>
        parseCanaryPayload
            ? ParseCanaryResult(decoded.Text).Text.Length == 0
            : string.IsNullOrWhiteSpace(decoded.Text) && (decoded.Tokens is null || decoded.Tokens.Length == 0);

    // The gain is capped so near-silence is not blown up into noise.
    internal static float[] NormalizeLevel(float[] audioSamples, int start, int end, float targetPeak = TargetPeak)
    {
        var peak = 0f;
        for (var i = start; i < end; i++)
            peak = Math.Max(peak, Math.Abs(audioSamples[i]));

        if (peak <= 0 || peak >= targetPeak)
            return start == 0 && end == audioSamples.Length ? audioSamples : audioSamples[start..end];

        var gain = Math.Min(targetPeak / peak, MaximumGain);
        var scaled = new float[end - start];
        for (var i = 0; i < scaled.Length; i++)
            scaled[i] = audioSamples[start + i] * gain;
        return scaled;
    }

    private static float[] Scale(float[] samples, float gain)
    {
        var scaled = new float[samples.Length];
        for (var i = 0; i < scaled.Length; i++)
            scaled[i] = Math.Clamp(samples[i] * gain, -1f, 1f);
        return scaled;
    }

    private static float Rms(ReadOnlySpan<float> samples)
    {
        if (samples.Length == 0)
            return 0f;
        double sum = 0;
        // ReSharper disable once LoopCanBeConvertedToQuery -- up to 240k samples per chunk; keep the allocation-free loop.
        foreach (var sample in samples)
            sum += (double)sample * sample;
        return (float)Math.Sqrt(sum / samples.Length);
    }

    private static IEnumerable<SherpaChunkWindow> CreateChunks(
        float[] audioSamples,
        bool parseCanaryPayload,
        int maximumChunkSampleCount,
        CancellationToken ct
    ) =>
        CreateChunks(
            audioSamples,
            parseCanaryPayload ? 0 : BoundaryContextSampleCount,
            maximumChunkSampleCount,
            ct
        );

    internal static IReadOnlyList<SherpaChunkWindow> PlanQwenChunks(float[] audioSamples) =>
        CreateChunks(audioSamples, 0, QwenMaximumChunkSampleCount, CancellationToken.None).ToArray();

    private static IEnumerable<SherpaChunkWindow> CreateChunks(
        float[] audioSamples,
        int context,
        int maximumChunkSampleCount,
        CancellationToken ct
    )
    {
        ct.ThrowIfCancellationRequested();

        // Preserve the existing single-call path for short recordings, including an
        // empty recording. Only long audio pays the copy/overlap cost.
        var start = 0;
        var ownedStart = 0;
        while (audioSamples.Length - start > maximumChunkSampleCount)
        {
            ct.ThrowIfCancellationRequested();
            // The context after the cut must still fit in this chunk.
            var latestCut = start + maximumChunkSampleCount - context;
            // Spread what is left evenly: Parakeet decodes a short final chunk of real
            // speech to nothing.
            var ownedPerChunk = maximumChunkSampleCount - 2 * context;
            var chunksLeft = (audioSamples.Length - ownedStart + ownedPerChunk - 1) / ownedPerChunk;
            var target = ownedStart + (audioSamples.Length - ownedStart) / chunksLeft;
            var cut = FindLowEnergyCut(
                audioSamples,
                Math.Max(ownedStart + EnergyWindowSampleCount, target - BoundarySearchSampleCount / 2),
                Math.Min(latestCut, target + BoundarySearchSampleCount / 2)
            );
            yield return new SherpaChunkWindow(start, cut + context, ownedStart, cut);
            ownedStart = cut;
            start = cut - context;
        }

        ct.ThrowIfCancellationRequested();
        yield return new SherpaChunkWindow(start, audioSamples.Length, ownedStart, audioSamples.Length);
    }

    private static int FindLowEnergyCut(float[] audioSamples, int searchStart, int latestCut)
    {
        const int halfWindow = EnergyWindowSampleCount / 2;
        var bestCut = latestCut;
        var bestEnergy = double.MaxValue;

        for (
            var candidate = searchStart;
            candidate <= latestCut;
            candidate += EnergySearchStrideSampleCount
        )
        {
            var windowStart = Math.Max(0, candidate - halfWindow);
            var windowEnd = Math.Min(audioSamples.Length, candidate + halfWindow);
            double energy = 0;
            for (var i = windowStart; i < windowEnd; i++)
                energy += audioSamples[i] * audioSamples[i];

            energy /= Math.Max(1, windowEnd - windowStart);
            // <= so a tie (digital silence across the search window) keeps the
            // latest candidate, producing the longest chunk instead of the shortest.
            // ReSharper disable once InvertIf -- inverting would add a `continue` to a two-line accumulator body.
            if (energy <= bestEnergy)
            {
                bestEnergy = energy;
                bestCut = candidate;
            }
        }

        return bestCut;
    }

    // Groups a chunk's tokens into words with absolute times. Returns null when the
    // timings or durations are unusable or the tokens do not spell sherpa's own text,
    // since the merged transcript is rebuilt from tokens.
    private static List<TimedWord>? TryCreateTimedWords(
        SherpaDecodeChunk decoded,
        string text,
        SherpaChunkWindow chunk
    )
    {
        // sherpa reports a chunk with no speech as no tokens and no timing arrays.
        if (decoded.Tokens is null || decoded.Tokens.Length == 0)
            return text.Length == 0 ? [] : null;
        // Reconciling chunks needs decoded word extents; inferred ends are guesses.
        if (decoded.Timestamps is null || decoded.Durations?.Length != decoded.Tokens.Length)
            return null;
        if (
            !string.Equals(
                NormalizeSpelling(string.Concat(decoded.Tokens).Replace('▁', ' ')),
                NormalizeSpelling(text),
                StringComparison.Ordinal
            )
        )
            return null;

        var chunkSeconds = (chunk.End - chunk.Start) / (double)SampleRate;
        var timings = TranscriptionTokenTimings.Create(
            decoded.Tokens,
            decoded.Timestamps,
            decoded.Durations,
            chunkSeconds
        );
        if (timings.Length != decoded.Tokens.Length)
            return null;

        var offset = chunk.Start / (double)SampleRate;
        var groups = new List<List<TimedToken>>();
        for (var i = 0; i < timings.Length; i++)
        {
            var timing = timings[i];
            // Clamped: adding the offset can round an end at the chunk's last sample past
            // the recording's end, which would discard every timing.
            var absolute = timing with
            {
                StartSeconds = timing.StartSeconds + offset,
                EndSeconds = Math.Min(timing.EndSeconds + offset, chunk.End / (double)SampleRate),
            };
            if (
                groups.Count == 0
                || (timing.Text.Length > 0 && (timing.Text[0] == '▁' || char.IsWhiteSpace(timing.Text[0])))
            )
                groups.Add([]);

            // Without a positive duration, the last token is stretched to the chunk's
            // end. That end is not evidence of sound, so reconciliation ignores it.
            var inferredToChunkEnd =
                !(float.IsFinite(decoded.Durations[i]) && decoded.Durations[i] > 0)
                && timing.EndSeconds >= chunkSeconds;
            groups[^1].Add(
                new TimedToken(
                    absolute,
                    inferredToChunkEnd ? absolute.StartSeconds : absolute.EndSeconds,
                    absolute.StartSeconds
                        + Math.Max(EdgeFrameSeconds, float.IsFinite(decoded.Durations[i]) ? decoded.Durations[i] : 0)
                )
            );
        }

        var words = groups.Select(group => new TimedWord(group)).Where(word => word.Text.Length > 0).ToList();
        var spelling = string.Join(' ', SplitTokens(text));
        var position = 0;
        foreach (var word in words)
        {
            var spaced = position < spelling.Length && spelling[position] == ' ';
            word.AttachedInText =
                position > 0 && !spaced && word.Text.StartsWith("<unk>", StringComparison.Ordinal);
            position += word.Text.Length + (spaced ? 1 : 0);
        }

        return words;
    }

    // Replaces the earlier chunk's words in the shared audio with one reading of it.
    // Words both chunks heard are paired by sequence; the earlier chunk keeps the words
    // before the pair nearest the cut, the later chunk that pair and the rest. With no
    // pair, the cut divides them, except where only one chunk heard anything.
    private static void MergeSeam(
        List<TimedWord> words,
        List<TimedWord> next,
        SherpaChunkWindow earlier,
        SherpaChunkWindow later
    )
    {
        var cut = later.OwnedStart / (double)SampleRate;
        var sharedStart = later.Start / (double)SampleRate;
        var earlierEnd = earlier.End / (double)SampleRate;

        // By end, so a long word running into the shared audio is reconciled too.
        var first = words.Count;
        while (first > 0 && words[first - 1].KnownEnd > sharedStart - MaximumSeamShiftSeconds)
            first--;
        var a = words[first..];
        var b = next.TakeWhile(word => word.Start < earlierEnd + MaximumSeamShiftSeconds).ToList();

        var pairs = AlignSeam(a, b, sharedStart, earlierEnd);
        var region = new List<TimedWord>();
        if (pairs.Count == 0)
        {
            // Each word goes to the side of the cut most of it lies on. A later word at
            // its chunk's first sample, mostly inside a complete earlier word, is its tail.
            var keptB = b.Where(word =>
                    word.Midpoint >= cut
                    && !(
                        word.Start < sharedStart + EdgeFrameSeconds
                        && a.Exists(other =>
                            other.Start < word.Start
                            && other.EndKnown
                            && other.AcousticEnd < earlierEnd - EdgeFrameSeconds
                            && OverlapSeconds(other, word) > (word.KnownEnd - word.Start) / 2
                        )
                    )
                )
                .ToList();
            // A word read on both sides, or neither, is kept once from the later chunk,
            // which times the shared audio more closely.
            foreach (var rejected in a.Where(word => word.Midpoint >= cut))
            {
                // Already read by a word the later chunk kept.
                if (keptB.Exists(word => OverlapSeconds(rejected, word) > -SeamDriftSeconds))
                    continue;
                var rescued = b.Where(word =>
                        word.Midpoint < cut
                        && !keptB.Contains(word)
                        && word.Start >= sharedStart + EdgeFrameSeconds
                        && Math.Abs(rejected.Start - word.Start) <= MaximumSeamShiftSeconds
                    )
                    .MinBy(word => Math.Abs(rejected.Start - word.Start));
                if (rescued is not null)
                    keptB.Add(rescued);
            }
            keptB = [.. b.Where(keptB.Contains)];
            var respelled = AlignRespelled(a, b, sharedStart, earlierEnd)
                .Where(pair => keptB.Contains(b[pair.B]))
                .Select(pair => a[pair.A])
                .ToList();
            region.AddRange(
                a.Where(word =>
                    word.Midpoint < cut
                    && !respelled.Contains(word)
                    && !keptB.Exists(other => OverlapSeconds(word, other) > SeamDriftSeconds)
                )
            );
            region.AddRange(keptB);

            // A chunk can miss a word on its own side of the cut. The other chunk's copy fills in, unless it
            // may be cut off at that chunk's first or last sample.
            var missedByLater = a.Where(word =>
                word.Midpoint >= cut
                && word.EndKnown
                && word.AcousticEnd < earlierEnd
                && !b.Exists(other => CanBeSameAudio(word, other))
            );
            foreach (var word in missedByLater)
                InsertInOrder(a, word);
            var missedByEarlier = b.Where(word =>
                word.Midpoint < cut
                && word.Start > sharedStart + EdgeFrameSeconds / 2
                && !a.Exists(other => CanBeSameAudio(word, other))
            );
            foreach (var word in missedByEarlier)
                InsertInOrder(b, word);
        }
        else
        {
            var anchor = pairs.MinBy(pair => Math.Abs((a[pair.A].Start + b[pair.B].Start) / 2 - cut));
            region.AddRange(a.Take(anchor.A));
            region.AddRange(b.Skip(anchor.B));

            // Both copies of a pair are the same word. Keep the one with an unknown marker, as the
            // other is missing a character; otherwise the one not cut off at its chunk's edge.
            foreach (var (i, j) in pairs)
            {
                var clippedA = !a[i].EndKnown || a[i].AcousticEnd >= earlierEnd - EdgeFrameSeconds;
                var clippedB = b[j].Start < sharedStart + EdgeFrameSeconds;
                var markedA = HasMarker(a[i].Text);
                var markedB = HasMarker(b[j].Text);
                if (markedA == markedB && clippedA == clippedB)
                    continue;
                var kept = i < anchor.A ? a[i] : b[j];
                var preferB = markedA == markedB ? clippedA : markedB;
                region[region.IndexOf(kept)] = preferB ? b[j] : a[i];
            }
        }

        words.RemoveRange(first, a.Count);
        words.AddRange(region);
        words.AddRange(next.Skip(b.Count));
        return;

        // Words that start together keep their chunk's order.
        void InsertInOrder(List<TimedWord> chunk, TimedWord word)
        {
            var position = chunk.IndexOf(word);
            var index = region.FindIndex(other => other.Start > word.Start || chunk.IndexOf(other) > position);
            region.Insert(index < 0 ? region.Count : index, word);
        }
    }

    // Longest common subsequence of the two readings, pairing only the same word timed
    // close enough to be one utterance. Among equally long alignments, the one whose
    // pairs are timed closest wins, so a repeat pairs with its own copy.
    private static List<(int A, int B)> AlignSeam(
        List<TimedWord> a,
        List<TimedWord> b,
        double sharedStart,
        double earlierEnd,
        Func<string, string, bool>? isSameSpelling = null
    )
    {
        isSameSpelling ??= string.Equals;
        // Each pair scores more than any total timing difference can subtract.
        const double pairScore = 1000;
        var scores = new double[a.Count + 1, b.Count + 1];
        var paired = new bool[a.Count, b.Count];
        for (var i = a.Count - 1; i >= 0; i--)
        {
            for (var j = b.Count - 1; j >= 0; j--)
            {
                scores[i, j] = Math.Max(scores[i + 1, j], scores[i, j + 1]);
                if (!IsSameWord(a[i], b[j]))
                    continue;
                var withPair = scores[i + 1, j + 1] + pairScore - Math.Abs(a[i].Start - b[j].Start);
                // ReSharper disable once InvertIf -- the positive form records the pairing choice it makes.
                if (withPair >= scores[i, j])
                {
                    scores[i, j] = withPair;
                    paired[i, j] = true;
                }
            }
        }

        var pairs = new List<(int A, int B)>();
        int x = 0, y = 0;
        while (x < a.Count && y < b.Count)
        {
            if (paired[x, y])
            {
                pairs.Add((x, y));
                x++;
                y++;
            }
            else if (scores[x + 1, y] >= scores[x, y + 1])
                x++;
            else
                y++;
        }

        return pairs;

        // Copies of one utterance must each lie in audio the other chunk also heard;
        // the later chunk's copies run late by up to the drift tolerance. Copies that
        // overlap pair however far apart they start, as a clipped copy may.
        bool IsSameWord(TimedWord earlier, TimedWord later) =>
            earlier.KnownEnd > sharedStart
            && later.Start < earlierEnd + SeamDriftSeconds
            && (
                Math.Abs(earlier.Start - later.Start) <= MaximumSeamShiftSeconds
                || OverlapSeconds(earlier, later) > 0
            )
            && isSameSpelling(earlier.Key, later.Key);
    }

    // Words the chunks spelled differently ("Reed page" / "Read pages"). Alike words can also be neighbours of
    // which each chunk heard one. Those follow one another, so the two paired stretches must overlap, and not
    // through a word from before the shared audio, which can be stretched into it.
    private static List<(int A, int B)> AlignRespelled(
        List<TimedWord> a,
        List<TimedWord> b,
        double sharedStart,
        double earlierEnd
    )
    {
        var pairs = AlignSeam(a, b, sharedStart, earlierEnd, AreAlike)
            .SkipWhile(pair => a[pair.A].Start < sharedStart)
            .ToList();
        if (
            pairs.Count == 0
            || (pairs is [var (i, j)] && Math.Min(a[i].Key.Length, b[j].Key.Length) < MinimumLoneRespelledLength)
        )
            return [];
        var (firstA, firstB) = (a[pairs[0].A], b[pairs[0].B]);
        var (lastA, lastB) = (a[pairs[^1].A], b[pairs[^1].B]);
        var overlap = Math.Min(lastA.KnownEnd, lastB.KnownEnd) - Math.Max(firstA.Start, firstB.Start);
        return overlap > TouchingSeconds ? pairs : [];
    }

    private static bool AreAlike(string a, string b) => EditDistance(a, b) * 3 <= Math.Max(a.Length, b.Length);

    private static int EditDistance(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var substituted = diagonal + (a[i - 1] == b[j - 1] ? 0 : 1);
                diagonal = row[j];
                row[j] = Math.Min(substituted, Math.Min(row[j - 1], row[j]) + 1);
            }
        }

        return row[^1];
    }

    // Whether one can be a reading of the same audio as the other: close enough, allowing for the drift between
    // the chunks' timings, or alike, as the same word was once timed 0.51 s apart.
    private static bool CanBeSameAudio(TimedWord a, TimedWord b) =>
        Math.Abs(a.Start - b.Start) <= MaximumSeamShiftSeconds
        || OverlapSeconds(a, b) >= -SeamDriftSeconds
        || AreAlike(a.Key, b.Key);

    private static double OverlapSeconds(TimedWord a, TimedWord b) =>
        Math.Min(a.KnownEnd, b.KnownEnd) - Math.Max(a.Start, b.Start);

    // Text for the untimed fallback: the timed words so far, plus as much of the last
    // timed chunk's complete words past its cut as the next chunk does not restate.
    private static string SeedUntimedText(List<TimedWord> words, SherpaChunkWindow last, string next)
    {
        var cut = last.OwnedEnd / (double)SampleRate;
        var lastEnd = last.End / (double)SampleRate;
        var ownedCount = words.Count;
        while (ownedCount > 0 && words[ownedCount - 1].Start >= cut)
            ownedCount--;
        var owned = words[..ownedCount];
        // A word sounding up to the chunk's last sample was likely cut off.
        var tail = words[ownedCount..]
            .Where(word => word.EndKnown && word.AcousticEnd < lastEnd - EdgeFrameSeconds)
            .ToArray();

        // The next chunk may restate only part of the tail, or only owned words; seam on
        // the longest tail prefix it overlaps rather than duplicating.
        var tailLength = tail.Length;
        while (tailLength > 0 && CountTokenOverlap(SpellAsText([.. owned, .. tail[..tailLength]]), next) == 0)
            tailLength--;
        if (CountTokenOverlap(SpellAsText([.. owned, .. tail[..tailLength]]), next) == 0)
            tailLength = tail.Length;
        return SpellAsText([.. owned, .. tail[..tailLength]]);
    }

    // Each chunk's own timings are ordered, but the two chunks' clocks drift, so a word
    // after a seam can start a little before the word kept ahead of it. Shifting it to
    // its predecessor's start keeps the transcript's timings instead of discarding them all.
    private static VocabularyTokenTiming[] KeepStartsInOrder(IEnumerable<VocabularyTokenTiming> timings)
    {
        var ordered = new List<VocabularyTokenTiming>();
        foreach (var timing in timings)
        {
            var start = ordered.Count == 0
                ? timing.StartSeconds
                : Math.Max(timing.StartSeconds, ordered[^1].StartSeconds);
            var shift = start - timing.StartSeconds;
            ordered.Add(
                shift <= 0
                    ? timing
                    : timing with { StartSeconds = start, EndSeconds = timing.EndSeconds + shift }
            );
        }

        return [.. ordered];
    }

    private static bool AreOrdered(VocabularyTokenTiming[] timings, double audioSeconds)
    {
        // ReSharper disable once LoopCanBeConvertedToQuery -- each timing is checked against its predecessor by index; a query would obscure that.
        for (var i = 0; i < timings.Length; i++)
        {
            var timing = timings[i];
            if (
                !(timing.EndSeconds > timing.StartSeconds)
                || timing.EndSeconds > audioSeconds
                || (i > 0 && timing.StartSeconds < timings[i - 1].StartSeconds)
            )
                return false;
        }

        return true;
    }

    // Spaces timed words as their chunks' texts did, so they match a chunk that has only text.
    private static string SpellAsText(List<TimedWord> words) =>
        string.Concat(words.Select(word => word.AttachedInText ? word.Text : " " + word.Text)).Trim();

    // sherpa's text drops the space before a separate unknown-token marker; its tokens keep it.
    private static string NormalizeSpelling(string text) =>
        string.Join(' ', SplitTokens(text)).Replace(" <unk>", "<unk>", StringComparison.Ordinal);

    // Untimed fallback: drop the longest run (up to the shared audio's capacity) that
    // ends the accumulated text and begins the next chunk, ignoring case and edge
    // punctuation the cut may have changed.
    private static string StitchTokenOverlap(string accumulated, string next)
    {
        if (string.IsNullOrWhiteSpace(accumulated))
            return next.Trim();
        if (string.IsNullOrWhiteSpace(next))
            return accumulated.Trim();

        var kept = SplitTokens(accumulated);
        var nextTokens = SplitTokens(next);
        var overlap = CountTokenOverlap(accumulated, next, ignoreMarkers: true);
        for (var i = 0; i < overlap; i++)
        {
            if (!HasMarker(kept[^(overlap - i)]) && HasMarker(nextTokens[i]))
                kept[^(overlap - i)] = nextTokens[i];
        }

        return string.Join(' ', kept.Concat(nextTokens.Skip(overlap)));
    }

    // Choosing which tail to keep needs exact matches: "Johnson" must not match a restated
    // "Johnson<unk>" that comes before it.
    private static int CountTokenOverlap(string accumulated, string next, bool ignoreMarkers = false)
    {
        Func<string, string> key = ignoreMarkers ? WordKey : MarkedWordKey;
        var accumulatedTokens = SplitTokens(accumulated);
        var nextTokens = SplitTokens(next);
        var maximumOverlap = Math.Min(
            MaximumFallbackOverlapWords,
            Math.Min(accumulatedTokens.Length, nextTokens.Length)
        );
        for (var length = maximumOverlap; length > 0; length--)
        {
            var matches = true;
            for (var i = 0; i < length; i++)
            {
                // ReSharper disable once InvertIf -- already the inverted mismatch guard; inverting again would re-nest the loop body.
                if (
                    !string.Equals(
                        key(accumulatedTokens[accumulatedTokens.Length - length + i]),
                        key(nextTokens[i]),
                        StringComparison.Ordinal
                    )
                )
                {
                    matches = false;
                    break;
                }
            }

            // ReSharper disable once InvertIf -- the positive form states the "overlap found" case that ends the search.
            if (matches)
                return length;
        }

        return 0;
    }

    private static string[] SplitTokens(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    // One chunk may miss a character the other wrote as an unknown marker. A word that is
    // only a marker keeps it, so its key is not empty.
    private static string WordKey(string word)
    {
        var unmarked = MarkedWordKey(word.Replace(UnknownTokens.Marker, string.Empty, StringComparison.Ordinal));
        return unmarked.Length > 0 ? unmarked : MarkedWordKey(word);
    }

    private static string MarkedWordKey(string word) =>
        word.Trim().Trim(s_punctuationToTrim).Replace('’', '\'').ToUpperInvariant();

    private static bool HasMarker(string word) => word.Contains(UnknownTokens.Marker, StringComparison.Ordinal);

    private static readonly char[] s_punctuationToTrim =
        ['.', ',', '!', '?', ';', ':', '"', '\'', '“', '”', '‘', '’', '¿', '¡', '…', '(', ')'];

    // EmittedEnd uses only the decoder's own duration: the timing of a token without one runs on to the
    // next token, across any speech missing between them.
    private readonly record struct TimedToken(
        VocabularyTokenTiming Timing,
        double AcousticEnd,
        double EmittedEnd
    );

    private sealed class TimedWord(List<TimedToken> tokens)
    {
        internal VocabularyTokenTiming[] Tokens { get; } =
            tokens.Select(token => token.Timing).ToArray();
        internal double Start => Tokens[0].StartSeconds;
        internal double AcousticEnd { get; } = tokens.Max(token => token.AcousticEnd);
        // False when the last token's end was only inferred to the chunk's end.
        internal bool EndKnown { get; } = tokens[^1].AcousticEnd > tokens[^1].Timing.StartSeconds;
        internal double KnownEnd => EndKnown ? AcousticEnd : tokens[^1].Timing.StartSeconds + EdgeFrameSeconds;
        internal double EmittedEnd { get; } = tokens.Max(token => token.EmittedEnd);
        internal double Midpoint => (Start + KnownEnd) / 2;
        internal string Text { get; } =
            string.Concat(tokens.Select(token => token.Timing.Text)).Replace('▁', ' ').Trim();
        internal string Key => WordKey(Text);

        internal TimedWord EndingBy(double seconds) =>
            new(
                tokens
                    .Select(token =>
                        token.Timing.EndSeconds > seconds && token.Timing.StartSeconds < seconds
                            ? new TimedToken(
                                token.Timing with { EndSeconds = seconds },
                                Math.Min(token.AcousticEnd, seconds),
                                Math.Min(token.EmittedEnd, seconds)
                            )
                            : token
                    )
                    .ToList()
            )
            {
                AttachedInText = AttachedInText,
            };
        // An unknown-token marker the chunk's text wrote without a space before it.
        internal bool AttachedInText { get; set; }
    }

    private static SherpaDecodeResult ParseCanaryResult(string rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
            return new SherpaDecodeResult(string.Empty, null, []);

        try
        {
            using var json = JsonDocument.Parse(rawText);
            if (json.RootElement.ValueKind != JsonValueKind.Object)
                return new SherpaDecodeResult(rawText.Trim(), null, []);

            // GetString() throws InvalidOperationException on a number or boolean,
            // which the JsonException handler below would not catch.
            var text = rawText.Trim();
            if (json.RootElement.TryGetProperty("text", out var textNode)
                && textNode.ValueKind is JsonValueKind.String or JsonValueKind.Null)
            {
                text = textNode.GetString()?.Trim() ?? string.Empty;
            }

            string? language = null;
            // ReSharper disable once InvertIf -- the positive TryGetProperty form reads better than an inverted skip.
            // ValueKind guard: GetString() throws on a non-string element, so a canary payload
            // with a numeric or boolean "lang" must fall back rather than fault the decode.
            if (json.RootElement.TryGetProperty("lang", out var languageNode)
                && languageNode.ValueKind == JsonValueKind.String)
            {
                var parsed = languageNode.GetString();
                if (!string.IsNullOrWhiteSpace(parsed))
                    language = parsed;
            }

            return new SherpaDecodeResult(text, language, []);
        }
        catch (JsonException)
        {
            return new SherpaDecodeResult(rawText.Trim(), null, []);
        }
    }
}
