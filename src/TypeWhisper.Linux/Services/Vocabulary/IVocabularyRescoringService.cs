using TypeWhisper.PluginSDK;

namespace TypeWhisper.Linux.Services.Vocabulary;

public sealed record VocabularyRescoringInput(
    Guid RecordingId,
    string Text,
    byte[] Wav,
    IReadOnlyList<VocabularyTokenTiming> TokenTimings,
    bool TranslateRequested,
    string? EngineProviderId,
    string? EngineModelId
);

/// <summary>
///     <see cref="Eligible" /> is true only when the acoustic stage reached a decision; a busy,
///     timed-out or failed stage leaves the text-only booster to run.
/// </summary>
public sealed record VocabularyRescoringOutcome(
    string Text,
    bool Eligible,
    bool Applied,
    string? Error
)
{
    /// <summary>The accepted replacements in the input text's coordinates; <see cref="Text" /> applies them.</summary>
    public IReadOnlyList<VocabularyReplacement> Replacements { get; init; } = [];
}

public interface IVocabularyRescoringService
{
    // The loaded model for the Dictionary panel's status; a transcript is judged by the engine
    // that produced it, captured under its transcription lease.
    string? ActiveEngineBlocker { get; }
    bool IsEligible(
        IReadOnlyList<VocabularyTokenTiming> tokenTimings,
        bool translateRequested,
        string? engineProviderId,
        string? engineModelId
    );
    Task<VocabularyRescoringOutcome> RefineAsync(
        VocabularyRescoringInput input,
        CancellationToken ct
    );
}
