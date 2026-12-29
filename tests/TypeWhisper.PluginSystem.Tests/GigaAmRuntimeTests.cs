extern alias GigaAm;
using GigaAm::TypeWhisper.Plugin.GigaAm;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class GigaAmRuntimeTests
{
    private const int SampleRate = 16000;

    [Fact]
    public void VocabularyJoinsWordPiecesAndPunctuation()
    {
        var vocabulary = GigaAmVocabulary.Parse(
            "<unk> 0\n. 1\n, 2\n▁ 3\n▁При 4\nвет 5\n▁мир 6\n▁— 7\n▁« 8\n» 9\n<blk> 10\n"
        );

        Assert.Equal(10, vocabulary.BlankId);
        Assert.Equal("Привет, мир.", vocabulary.Text([4, 5, 2, 6, 1]));
        Assert.Equal("Привет — мир", vocabulary.Text([4, 5, 7, 6]));
        Assert.Equal("Привет «мир».", vocabulary.Text([4, 5, 8, 6, 9, 1]));
        Assert.Equal("мир.", vocabulary.Text([3, 6, 3, 1]));
        Assert.Equal("", vocabulary.Text([]));
    }

    [Fact]
    public void VocabularyAcceptsWindowsLineEndings()
    {
        var vocabulary = GigaAmVocabulary.Parse("▁да 0\r\n<blk> 1\r\n");

        Assert.Equal(1, vocabulary.BlankId);
        Assert.Equal("да", vocabulary.Text([0]));
    }

    [Theory]
    [InlineData("a 0\nb 1")]
    [InlineData("broken")]
    [InlineData("a 0\n<blk> 0")]
    [InlineData("a x\n<blk> 1")]
    public void VocabularyRejectsInvalidFiles(string text) =>
        Assert.Throws<InvalidDataException>(() => GigaAmVocabulary.Parse(text));

    [Fact]
    public void ShortAudioIsPaddedToOneSecond()
    {
        Assert.Equal(SampleRate, GigaAmRuntime.PadToMinimumDuration([0.5f]).Length);
        var longer = new float[20000];
        Assert.Same(longer, GigaAmRuntime.PadToMinimumDuration(longer));
    }

    [Fact]
    public void ArgmaxPicksTheFirstMaximum() =>
        Assert.Equal(1, GigaAmRuntime.Argmax([0.1f, 0.9f, 0.3f, 0.9f]));

    [Fact]
    public void AudioUpToTwentySecondsStaysOneChunk()
    {
        var samples = new float[20 * SampleRate];

        Assert.Equal(
            [(0, samples.Length)],
            GigaAmChunking.ChunkRanges(samples, GigaAmChunking.MaximumChunkSeconds * SampleRate)
        );
    }

    [Fact]
    public void LongAudioIsCutAtTheQuietestStretchNearAnEvenSplit()
    {
        // 50 s of tone in three chunks; the even splits fall near 16.7 s and 33.3 s.
        var samples = Tone(50 * SampleRate);
        Silence(samples, 16.4, 16.8);
        Silence(samples, 33.0, 33.5);

        var chunks = GigaAmChunking.ChunkRanges(
            samples,
            GigaAmChunking.MaximumChunkSeconds * SampleRate
        );

        Assert.Equal(3, chunks.Count);
        Assert.InRange(chunks[1].Offset / (double)SampleRate, 16.4, 16.8);
        Assert.InRange(chunks[2].Offset / (double)SampleRate, 33.0, 33.5);
        Assert.All(
            chunks,
            chunk => Assert.InRange(chunk.Count, 1, GigaAmChunking.MaximumChunkSeconds * SampleRate)
        );
        for (var index = 1; index < chunks.Count; index++)
        {
            Assert.Equal(chunks[index - 1].Offset + chunks[index - 1].Count, chunks[index].Offset);
        }

        Assert.Equal(samples.Length, chunks[^1].Offset + chunks[^1].Count);
    }

    [Fact]
    public void ChunkAfterAMidSentenceCutStartsLowercase()
    {
        Assert.Equal("Спустя десять лет", GigaAmChunking.Continuing("", "Спустя десять лет"));
        Assert.Equal(
            "эта истина верна.",
            GigaAmChunking.Continuing("Спустя десять лет", "Эта истина верна.")
        );
        Assert.Equal(
            "Новое предложение.",
            GigaAmChunking.Continuing("Эта истина верна.", "Новое предложение.")
        );
        Assert.Equal("Правда?", GigaAmChunking.Continuing("Это так?", "Правда?"));
        Assert.Equal("США подписали", GigaAmChunking.Continuing("Спустя десять лет", "США подписали"));
    }

    [Fact]
    public void ChunkTranscriptsAreJoinedWithOneSpace()
    {
        var transcript = GigaAmChunking.Append("", "Первая часть.");
        transcript = GigaAmChunking.Append(transcript, " ");
        transcript = GigaAmChunking.Append(transcript, " Вторая часть. ");

        Assert.Equal("Первая часть. Вторая часть.", transcript);
    }

    [Fact]
    public void WordsAreTimedByTheirLettersFromTheStartOfTheRecording()
    {
        GigaAmPiece[] pieces =
        [
            new("Е", 1, 1.04), new("вропа", 1.2, 1.24), new("", 1.5, 1.54), new("—", 1.5, 1.54), new("«", 2, 2.04), new("мир", 2.1, 2.14), new("».", 3.8, 3.84),
        ];

        // The first letter was lowercased after a mid-sentence cut.
        var words = GigaAmChunking.Words("европа — «мир».", pieces, 20);

        Assert.Equal([" европа —", " «мир»."], words.Select(word => word.Text));
        Assert.Equal([21.0, 22.1], words.Select(word => word.StartSeconds), (a, b) => Math.Abs(a - b) < 1e-6);
        // The closing punctuation came after a pause and does not stretch the word.
        Assert.Equal([21.24, 22.14], words.Select(word => word.EndSeconds), (a, b) => Math.Abs(a - b) < 1e-6);
        Assert.Empty(GigaAmChunking.Words("Европа", pieces, 0));
        Assert.Empty(GigaAmChunking.Words("другое — «мир».", pieces, 0));
    }

    [Fact]
    public void LongRecordingsTimeTheirWordsPerChunk()
    {
        var samples = new float[30 * SampleRate];
        using var recognizer = new PieceRecognizer(new GigaAmTranscript("Да. Нет", [new GigaAmPiece("Да", 1, 1.04), new GigaAmPiece(".", 1.1, 1.14), new GigaAmPiece("Нет", 2, 2.04)]));

        var result = GigaAmPlugin.Transcribe(recognizer, samples, CancellationToken.None);

        Assert.Equal("Да. Нет да. Нет", result.Text);
        Assert.Equal([" Да.", " Нет", " да.", " Нет"], result.TokenTimings.Select(word => word.Text));
        Assert.Equal(result.Segments[1].Start + 1, result.TokenTimings[2].StartSeconds, 6);
    }

    private sealed class PieceRecognizer(GigaAmTranscript transcript) : IGigaAmRecognizer
    {
        public GigaAmTranscript Transcribe(float[] samples, CancellationToken cancellationToken) => transcript;

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "implements IDisposable")]
        public void Dispose() { }
    }

    private static float[] Tone(int length)
    {
        var samples = new float[length];
        for (var index = 0; index < length; index++)
        {
            samples[index] = 0.5f * MathF.Sin(index * 0.05f);
        }

        return samples;
    }

    private static void Silence(float[] samples, double fromSeconds, double toSeconds) =>
        Array.Clear(
            samples,
            (int)(fromSeconds * SampleRate),
            (int)((toSeconds - fromSeconds) * SampleRate)
        );
}
