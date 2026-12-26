namespace TypeWhisper.Plugin.ParakeetCtc;

// Scores are per-token averages, so a point is a lot. The values are tuned on real recordings; see README.md.
public static class CtcBiasPolicy
{
    // Help for a term over the recognized word. FluidAudio's 4.5 let a term win against audio that fits the word.
    private const double Bonus = 3;
    private const int BonusMatchingLetters = 4;

    // "The" is one letter from "Theo": terms that short get no help and must win by this much.
    private const double ShortTermMargin = .5;

    // Below this average the English model can't follow the speech (another language, noise), so only long
    // terms spelled nearly the same are left.
    private const double FollowedSpeechScore = -2.5;
    private const int UnfollowedMatchingLetters = 5;
    private const double UnfollowedSimilarity = .75;

    public static float MinimumSimilarity(
        // ReSharper disable once UnusedParameter.Global -- keep the policy contract independent of vocabulary size.
        int termCount
    ) => .60f;

    /// <summary>Whether the model recognizes the transcript's words in the audio, given one score per word.</summary>
    public static bool FollowsSpeech(IReadOnlyCollection<double> wordScores) =>
        wordScores.Count > 0 && wordScores.Average() >= FollowedSpeechScore;

    public static bool Accept(
        double original,
        double preferred,
        double similarity,
        int matchingLetters,
        bool followsSpeech
    )
    {
        if (!double.IsFinite(original) || !double.IsFinite(preferred))
            return false;
        if (
            !followsSpeech
            && (matchingLetters < UnfollowedMatchingLetters || similarity < UnfollowedSimilarity)
        )
            return false;
        return matchingLetters >= BonusMatchingLetters
            ? preferred + Bonus > original
            : preferred > original + ShortTermMargin;
    }
}
