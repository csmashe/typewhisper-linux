namespace TypeWhisper.Plugin.SherpaOnnx;

// Parakeet can stop writing words partway through a chunk and resume later, or write none at all, as if
// nothing had been said. The same speech usually decodes in a different stretch of audio, so audible
// stretches without words are decoded again.
internal sealed partial class SherpaDecodeCoordinator
{
    private const double MinimumGapSeconds = 2;
    private const double MinimumAudibleSeconds = 1;
    private const double LevelSeconds = EnergyWindowMilliseconds / 1000.0;

    // Relative to the median level of the chunk's recognized speech: pauses, breaths and room noise stay below.
    private const double AudibleLevelRatio = 0.25;

    // Different words per audible second. Speech has two or three; what Parakeet makes up from noise is a few
    // words in many seconds, or one word over and over.
    private const double MinimumWordRate = 0.5;

    // Audio decoded on each side of a gap, one attempt each. Which length works varies from gap to gap.
    private static readonly double[] s_gapContextSeconds = [3, 8, 1, 5];

    private void RecoverMissingSpeech(
        float[] audioSamples,
        SherpaChunkWindow chunk,
        List<TimedWord> words,
        CancellationToken ct
    )
    {
        float[]? levels = null;
        double? threshold = null;
        // The same samples fail the same way, so no stretch is decoded twice.
        var decoded = new HashSet<(int Start, int End)> { (chunk.Start, chunk.End) };
        for (var attempt = 0; attempt < s_gapContextSeconds.Length; attempt++)
        {
            // Backwards, so inserted words do not move the gaps still to be visited.
            for (var next = words.Count; next >= 0; next--)
            {
                var gapStart = next == 0 ? chunk.Start / (double)SampleRate : words[next - 1].EmittedEnd;
                var gapEnd = next == words.Count ? chunk.End / (double)SampleRate : words[next].Start;
                if (gapEnd - gapStart < MinimumGapSeconds)
                    continue;

                levels ??= MeasureLevels(audioSamples, chunk);
                threshold ??= AudibleLevel(audioSamples, chunk, words, levels);
                if (
                    FindAudible(levels, chunk, gapStart, gapEnd, threshold.Value) is not { } audible
                    || ChooseStretch(audioSamples, audible, attempt, decoded) is not { } stretch
                )
                    continue;

                ct.ThrowIfCancellationRequested();
                var result = _decode(NormalizeLevel(audioSamples, stretch.Start, stretch.End));
                ct.ThrowIfCancellationRequested();
                if (TryCreateTimedWords(result, result.Text.Trim(), stretch) is not { } heard)
                    continue;
                var missing = SelectMissing(words, next, heard, stretch, gapStart, gapEnd);
                missing.RemoveAll(word => !IsAudible(word, levels, chunk, threshold.Value));
                if (missing.Count == 0 || WordRate(missing, levels, chunk, stretch, gapStart, gapEnd, threshold.Value) < MinimumWordRate)
                    continue;

                InsertMissing(words, next, missing);
                threshold = null;
                _warn?.Invoke(
                    $"[SherpaOnnx] {gapStart:F1}-{gapEnd:F1} s had speech but no words; decoding it again recovered {missing.Count} words."
                );
            }
        }
    }

    private static float[] MeasureLevels(float[] audioSamples, SherpaChunkWindow chunk)
    {
        var levels = new float[(chunk.End - chunk.Start) / EnergyWindowSampleCount];
        for (var i = 0; i < levels.Length; i++)
            levels[i] = Rms(audioSamples.AsSpan(chunk.Start + i * EnergyWindowSampleCount, EnergyWindowSampleCount));
        return levels;
    }

    private static double LevelTime(SherpaChunkWindow chunk, int index) =>
        (chunk.Start + (index + 0.5) * EnergyWindowSampleCount) / SampleRate;

    // Without any words there is no speech to compare with, so the whole chunk counts unless it is silent.
    private static double AudibleLevel(
        float[] audioSamples,
        SherpaChunkWindow chunk,
        List<TimedWord> words,
        float[] levels
    )
    {
        var spoken = new List<float>();
        var word = 0;
        for (var i = 0; i < levels.Length; i++)
        {
            var time = LevelTime(chunk, i);
            while (word < words.Count && words[word].EmittedEnd <= time)
                word++;
            if (word < words.Count && words[word].Start <= time)
                spoken.Add(levels[i]);
        }

        if (spoken.Count == 0)
            return Rms(NormalizeLevel(audioSamples, chunk.Start, chunk.End)) < NotSilentRmsThreshold
                ? double.PositiveInfinity
                : 0;
        spoken.Sort();
        return spoken[spoken.Count / 2] * AudibleLevelRatio;
    }

    private static IEnumerable<double> AudibleTimes(
        float[] levels,
        SherpaChunkWindow chunk,
        double start,
        double end,
        double threshold
    ) =>
        Enumerable
            .Range(0, levels.Length)
            .Where(i => levels[i] >= threshold)
            .Select(i => LevelTime(chunk, i))
            .Where(time => time >= start && time < end);

    // Parakeet's times drift, so nearby sound counts. Without known words the threshold is 0, which digital
    // silence must still fail.
    private static bool IsAudible(TimedWord word, float[] levels, SherpaChunkWindow chunk, double threshold) =>
        AudibleTimes(
            levels,
            chunk,
            word.Start - MaximumSeamShiftSeconds,
            word.EmittedEnd + MaximumSeamShiftSeconds,
            Math.Max(threshold, double.Epsilon)
        ).Any();

    // The part of a gap from its first to its last audible moment, or null when it holds no missing speech.
    private static (double Start, double End)? FindAudible(
        float[] levels,
        SherpaChunkWindow chunk,
        double gapStart,
        double gapEnd,
        double threshold
    )
    {
        var times = AudibleTimes(levels, chunk, gapStart, gapEnd, threshold).ToList();
        return times.Count * LevelSeconds < MinimumAudibleSeconds
            ? null
            : (times[0] - LevelSeconds / 2, times[^1] + LevelSeconds / 2);
    }

    // The audible part with context, no longer than a chunk so Cancel waits no longer than for one. What does
    // not fit is cut from the end in the first attempts and from the start in the others. When that stretch
    // was already decoded, its halves are tried, the one with more of the audible part first.
    private SherpaChunkWindow? ChooseStretch(
        float[] audioSamples,
        (double Start, double End) audible,
        int attempt,
        HashSet<(int Start, int End)> decoded
    )
    {
        var context = s_gapContextSeconds[attempt];
        var start = Math.Max(0, (int)((audible.Start - context) * SampleRate));
        var end = Math.Min(audioSamples.Length, (int)((audible.End + context) * SampleRate));
        if (attempt < s_gapContextSeconds.Length / 2)
            end = Math.Min(end, start + _maximumChunkSampleCount);
        else
            start = Math.Max(start, end - _maximumChunkSampleCount);
        if (decoded.Add((start, end)))
            return new SherpaChunkWindow(start, end, start, end);

        var middle = start + (end - start) / 2;
        var cut = FindLowEnergyCut(audioSamples, middle - SampleRate / 2, middle + SampleRate / 2);
        var audibleMiddle = (audible.Start + audible.End) / 2 * SampleRate;
        foreach (var first in audibleMiddle <= middle ? new[] { true, false } : [false, true])
        {
            // Overlapping, since SelectMissing skips words at an edge inside the gap.
            var (halfStart, halfEnd) = first
                ? (start, cut + BoundaryContextSampleCount)
                : (cut - BoundaryContextSampleCount, end);
            if (decoded.Add((halfStart, halfEnd)))
                return new SherpaChunkWindow(halfStart, halfEnd, halfStart, halfEnd);
        }

        return null;
    }

    // The heard words that lie in the gap: those between the words already known on either side of it.
    private static List<TimedWord> SelectMissing(
        List<TimedWord> words,
        int next,
        List<TimedWord> heard,
        SherpaChunkWindow stretch,
        double gapStart,
        double gapEnd
    )
    {
        var start = stretch.Start / (double)SampleRate;
        var end = stretch.End / (double)SampleRate;
        var firstKnown = next;
        while (firstKnown > 0 && words[firstKnown - 1].KnownEnd > start)
            firstKnown--;
        var known = words.Skip(firstKnown).TakeWhile(word => word.Start < end).ToList();

        var from = 0;
        var to = heard.Count;
        foreach (var (a, b) in AlignSeam([.. known.Select(Emitted)], [.. heard.Select(Emitted)], start, end))
        {
            if (firstKnown + a < next)
                from = b + 1;
            else
                to = Math.Min(to, b);
        }

        // A stretch that starts or ends inside the gap may cut a word there; another attempt reads it whole.
        const double edge = BoundaryContextMilliseconds / 1000.0;
        if (start > gapStart)
            gapStart = start + edge;
        if (end < gapEnd)
            gapEnd = end - edge;
        var missing = heard
            .Take(to)
            .Skip(from)
            .Where(word =>
                (word.Start + word.EmittedEnd) / 2 is var middle
                && middle > gapStart
                && middle < gapEnd
                && (next == 0 || word.Start >= words[next - 1].Tokens[^1].StartSeconds)
                && (next == words.Count || word.Tokens[^1].StartSeconds < words[next].Start)
            )
            .ToList();
        RemoveBursts(missing);
        return missing;

        // Without an end inferred across the gap, which would pair a known word with a missing one.
        static TimedWord Emitted(TimedWord word) => word.EndingBy(word.EmittedEnd);
    }

    private static double WordRate(
        List<TimedWord> missing,
        float[] levels,
        SherpaChunkWindow chunk,
        SherpaChunkWindow stretch,
        double gapStart,
        double gapEnd,
        double threshold
    )
    {
        var start = Math.Max(gapStart, stretch.Start / (double)SampleRate);
        var end = Math.Min(gapEnd, stretch.End / (double)SampleRate);
        var audibleSeconds = AudibleTimes(levels, chunk, start, end, threshold).Count() * LevelSeconds;
        return audibleSeconds > 0 ? missing.Select(word => word.Key).Distinct().Count() / audibleSeconds : 0;
    }

    // Nobody says three words within one encoder frame. Parakeet writes such bursts ("and I'm not sure",
    // "of the case of the case") where it lost track of the audio.
    private static void RemoveBursts(List<TimedWord> words)
    {
        const double frame = EdgeFrameSeconds * 1.5;
        for (var first = 0; first < words.Count; first++)
        {
            var end = first + 1;
            while (end < words.Count && words[end].Start - words[end - 1].Start < frame)
                end++;
            if (Enumerable.Range(first, end - first).Any(i => i + 2 < end && words[i + 2].Start - words[i].Start < frame))
            {
                words.RemoveRange(first, end - first);
                first--;
            }
            else
                first = end - 1;
        }
    }

    // The word before a gap can carry an end inferred up to the word after it.
    private static void InsertMissing(List<TimedWord> words, int next, List<TimedWord> missing)
    {
        if (next < words.Count)
            missing[^1] = missing[^1].EndingBy(words[next].Start);
        if (next > 0)
            words[next - 1] = words[next - 1].EndingBy(missing[0].Start);
        words.InsertRange(next, missing);
    }
}
