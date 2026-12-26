using System.Text.Json;
using TypeWhisper.Plugin.ParakeetCtc;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class ParakeetCtcScoringTests
{
    private static readonly string[] s_merges = ["b c", "a b"];
    private static readonly int[] s_boundaryEncoding = [0, 1, 4];
    private static readonly int[] s_unboundedEncoding = [1, 4];

    [Theory]
    [InlineData("sherpa-onnx", "sherpa onnx")]
    [InlineData("AT-SPI", "AT SPI")]
    [InlineData("AT–SPI", "AT SPI")]
    [InlineData("AT—SPI", "AT SPI")]
    [InlineData("whisper.cpp", "whisper.cpp")]
    public void SpokenFormSeparatesHyphenatedWords(string term, string expected) =>
        Assert.Equal(expected, ParakeetCtcPlugin.SpokenForm(term));

    [Fact]
    public void AcousticEvidencePrefersMatchingLabel()
    {
        var emission = new CtcEmission([-0.1f, -8f, -5f], 1, 3, .08);
        Assert.True(
            CtcVocabularyScorer.Score(emission, [0], 2, 0, 1, CancellationToken.None)
                > CtcVocabularyScorer.Score(emission, [1], 2, 0, 1, CancellationToken.None)
        );
    }

    [Fact]
    public void RepeatedLabelsRequireBlankBetweenThem()
    {
        var twoFrames = new CtcEmission([0, -9, 0, -9], 2, 2, .08);
        Assert.Equal(
            double.NegativeInfinity,
            CtcVocabularyScorer.Score(twoFrames, [0, 0], 1, 0, 2, CancellationToken.None)
        );
        var separated = new CtcEmission([0, -9, -9, 0, 0, -9], 3, 2, .08);
        Assert.Equal(
            0,
            CtcVocabularyScorer.Score(separated, [0, 0], 1, 0, 3, CancellationToken.None)
        );
    }

    [Fact]
    public void WindowExcludesBetterEvidenceOutsideIt()
    {
        var emission = new CtcEmission([0, -9, -8, 0], 2, 2, .08);
        Assert.Equal(-8, CtcVocabularyScorer.Score(emission, [0], 1, 1, 2, CancellationToken.None));
        Assert.Equal(
            double.NegativeInfinity,
            CtcVocabularyScorer.Score(emission, [1], 1, 0, 2, CancellationToken.None)
        );
    }

    [Fact]
    public void ScoringHonorsCancellation()
    {
        var emission = new CtcEmission([0, -9], 1, 2, .08);
        Assert.Throws<OperationCanceledException>(() =>
            CtcVocabularyScorer.Score(emission, [0], 1, 0, 1, new CancellationToken(true))
        );
    }

    [Fact]
    public void DefaultSimilarityDoesNotDependOnTheNumberOfTerms()
    {
        Assert.Equal(.60f, CtcBiasPolicy.MinimumSimilarity(5));
        Assert.Equal(.60f, CtcBiasPolicy.MinimumSimilarity(500));
    }

    // Scores of real LibriSpeech and FLEURS recordings where the recognized word was right.
    [Theory]
    [InlineData("The -> Theo", -7.0, -7.6, .75, 3, true)]
    [InlineData("The -> Theo", -5.3, -8.4, .75, 3, true)]
    [InlineData("grass -> Sass", -2.5, -5.2, .6, 3, true)]
    [InlineData("cause -> Clause", -0.3, -4.7, .83, 5, true)]
    [InlineData("claws -> Clause", -0.0, -3.1, .67, 4, true)]
    [InlineData("ein -> Erin", -6.8, -3.9, .75, 3, false)]
    [InlineData("haben -> Karen", -6.0, -6.2, .6, 3, false)]
    [InlineData("den -> Deno", -4.8, -2.5, .75, 3, false)]
    [InlineData("sollte -> Svelte", -6.0, -5.5, .67, 4, false)]
    [InlineData("Forschung -> Vorsprung", -3.5, -4.5, .67, 6, false)]
    public void CorrectlyRecognizedWordsStay(
        string change, double original, double preferred, double similarity, int matchingLetters, bool followsSpeech) =>
        Assert.False(
            CtcBiasPolicy.Accept(original, preferred, similarity, matchingLetters, followsSpeech),
            change
        );

    // Scores of real and synthetic recordings where Parakeet misheard the term.
    [Theory]
    [InlineData("Versal -> Vercel", -1.1, -3.9, .67, 4, true)]
    [InlineData("Superbase -> Supabase", -0.8, -2.9, .78, 7, true)]
    [InlineData("Sylvia -> Silvia", -2.3, -4.6, .83, 5, true)]
    [InlineData("Ren -> Wren", -4.2, -2.8, .75, 3, true)]
    [InlineData("Superbase -> Supabase", -2.7, -3.7, .78, 7, false)]
    [InlineData("Kubanetes -> Kubernetes", -2.8, -2.3, .8, 8, false)]
    [InlineData("Mattellys -> Martellys", -3.1, -2.8, .89, 8, false)]
    public void MisheardTermsAreCorrected(
        string change, double original, double preferred, double similarity, int matchingLetters, bool followsSpeech) =>
        Assert.True(
            CtcBiasPolicy.Accept(original, preferred, similarity, matchingLetters, followsSpeech),
            change
        );

    [Fact]
    public void WordsWithoutAScoreAreNeverReplaced()
    {
        Assert.False(CtcBiasPolicy.Accept(double.NegativeInfinity, -1, 1, 9, true));
        Assert.False(CtcBiasPolicy.Accept(-1, double.NegativeInfinity, 1, 9, true));
    }

    // Typical word scores of an English and a German recording; one misheard word doesn't decide.
    [Fact]
    public void SpeechIsFollowedWhenItsWordsFitTheAudio()
    {
        Assert.True(CtcBiasPolicy.FollowsSpeech([-0.1, -0.4, -5.2, -0.3, -0.9]));
        Assert.False(CtcBiasPolicy.FollowsSpeech([-4.9, -1.8, -6.9, -3.5, -1.4, -6.6]));
        Assert.False(CtcBiasPolicy.FollowsSpeech([]));
    }

    [Fact]
    public void ScoresAreNormalizedByTokenCount()
    {
        var emission = new CtcEmission([-2, -90, -90, -90, -2, -90], 2, 3, .08);
        Assert.Equal(
            -2,
            CtcVocabularyScorer.Score(emission, [0, 1], 2, 0, 2, CancellationToken.None)
        );
    }

    [Fact]
    public void TokenizerUsesMergeRankNormalizationAndBoundaryVariants()
    {
        var folder = Path.Join(Path.GetTempPath(), "ctc-bpe-" + Guid.NewGuid());
        Directory.CreateDirectory(folder);
        try
        {
            var vocab = new Dictionary<string, int>
            {
                ["▁"] = 0,
                ["a"] = 1,
                ["b"] = 2,
                ["c"] = 3,
                ["bc"] = 4,
                ["ab"] = 5,
                ["t"] = 6,
                ["s"] = 7,
                ["p"] = 8,
                ["i"] = 9,
            };
            File.WriteAllLines(
                Path.Join(folder, "tokens.txt"),
                vocab.Select(p => $"{p.Key} {p.Value}").Append("<blk> 10")
            );
            File.WriteAllText(
                Path.Join(folder, "tokenizer.json"),
                JsonSerializer.Serialize(
                    new
                    {
                        model = new
                        {
                            type = "BPE",
                            vocab,
                            merges = s_merges,
                        },
                    }
                )
            );
            var tokenizer = new CtcTokenizer(Path.Join(folder, "tokens.txt"));
            Assert.Equal(s_boundaryEncoding, tokenizer.Encode("ＡBC"));
            Assert.Equal(s_unboundedEncoding, tokenizer.Encode("ABC", false));
            Assert.Empty(tokenizer.Encode("unknown"));
            Assert.Empty(tokenizer.Encode("AT-SPI"));
            Assert.NotEmpty(tokenizer.Encode(ParakeetCtcPlugin.SpokenForm("AT-SPI")));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }
}
