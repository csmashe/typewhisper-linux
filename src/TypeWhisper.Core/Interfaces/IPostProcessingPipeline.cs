using TypeWhisper.Core.Models;

namespace TypeWhisper.Core.Interfaces;

/// <summary>
///     Priority-based post-processing pipeline that applies corrections, snippets,
///     plugin processors, LLM prompts, and translation in a defined order.
/// </summary>
public interface IPostProcessingPipeline
{
    /// <summary>
    ///     Processes transcribed text through the full pipeline.
    /// </summary>
    Task<PostProcessingResult> ProcessAsync(
        string rawText,
        PipelineOptions options,
        CancellationToken ct = default
    );
}

/// <summary>
///     Options for configuring the post-processing pipeline.
/// </summary>
public sealed record PipelineOptions
{
    /// <summary>Applies app-aware formatting to text. Params: text, processName.</summary>
    public Func<string, string?, string>? AppFormatter { get; init; }

    /// <summary>Global number normalization setting.</summary>
    public bool TranscriptionNumberNormalizationEnabled { get; init; } = true;

    /// <summary>Whether model-supplied punctuation is preserved for one- or two-word utterances.</summary>
    public bool ShortUtterancePunctuationEnabled { get; init; } = true;

    /// <summary>Transcription task used to choose normalization languages.</summary>
    public TranscriptionTask TranscriptionTask { get; init; } = TranscriptionTask.Transcribe;

    /// <summary>Configured input language, such as "en", "de", or "auto".</summary>
    public string? ConfiguredLanguage { get; init; }

    /// <summary>Configured language hint candidates used when detected language does not normalize.</summary>
    public IReadOnlyList<string> ConfiguredLanguageCandidates { get; init; } = [];

    /// <summary>Regional spelling variant applied to final written English output.</summary>
    public EnglishOutputVariant EnglishOutputVariant { get; init; } = EnglishOutputVariant.AsTranscribed;

    /// <summary>Regional spelling variant applied to final written German output.</summary>
    public GermanOutputVariant GermanOutputVariant { get; init; } = GermanOutputVariant.AsTranscribed;

    /// <summary>Process name of the target app for formatting.</summary>
    public string? TargetProcessName { get; init; }

    /// <summary>Applies dictionary corrections to text.</summary>
    public Func<string, string>? DictionaryCorrector { get; init; }

    /// <summary>Applies vocabulary boosting to text.</summary>
    public Func<string, string>? VocabularyBooster { get; init; }

    /// <summary>Applies snippet expansion to text.</summary>
    public Func<string, string>? SnippetExpander { get; init; }

    /// <summary>Runs LLM prompt processing on text. Returns processed text.</summary>
    public Func<string, CancellationToken, Task<string>>? LlmHandler { get; init; }

    /// <summary>When true, LLM failures abort processing instead of falling back to the current text.</summary>
    public bool RequireLlmSuccess { get; init; }

    /// <summary>When set, applies local spoken formatting and replaces both legacy spoken passes.</summary>
    public Func<string, string>? SpokenFormatter { get; init; }

    /// <summary>Extends the English line-break and punctuation passes with the resolved language's commands.</summary>
    public Func<string, SpokenFormattingRuleCategory, string>? AutomaticSpokenFormatter { get; init; }

    /// <summary>
    ///     Takes trailing voice commands off the spoken text before cleanup, AI, snippets and translation run,
    ///     so words those produce are never read as commands.
    /// </summary>
    public Func<string, VoiceCommandParseResult>? VoiceCommandParser { get; init; }

    /// <summary>Applies cleanup before prompt actions and snippets.</summary>
    public Func<string, CancellationToken, Task<string>>? CleanupHandler { get; init; }

    /// <summary>
    ///     When true, "new line"/"new paragraph" are converted to actual line breaks before
    ///     LLM/cleanup runs. Done deterministically because LLMs are unreliable at honoring
    ///     verbal commands. Enabled for live dictation; off for file transcription (where the
    ///     phrase is content, not a command).
    /// </summary>
    public bool NormalizeSpokenLineBreaks { get; init; }

    /// <summary>
    ///     When true, "question mark" and "exclamation point/mark" are converted to
    ///     <c>?</c>/<c>!</c> before the LLM runs. Deterministic because both the fine-tuned
    ///     model and STT engine are intermittent on these. Enabled for live dictation;
    ///     off for file transcription (where the phrase is content, not a command).
    /// </summary>
    public bool NormalizeSpokenPunctuation { get; init; }

    /// <summary>Translates text. Params: text, sourceLang, targetLang. Returns translated text.</summary>
    public Func<
        string,
        string,
        string,
        CancellationToken,
        Task<string>
    >? TranslationHandler { get; init; }

    /// <summary>Translation target language, or null if no translation needed.</summary>
    public string? TranslationTarget { get; init; }

    /// <summary>When true, translation failures abort processing instead of falling back to the current text.</summary>
    public bool RequireTranslationSuccess { get; init; }

    /// <summary>
    ///     What only translation takes as the source language, "auto" when unknown. Null uses
    ///     <see cref="DetectedLanguage" />, then <see cref="EffectiveSourceLanguage" />.
    /// </summary>
    public string? TranslationSourceLanguage { get; init; }

    /// <summary>Effective source language for translation (e.g. "de", "en").</summary>
    public string? EffectiveSourceLanguage { get; init; }

    /// <summary>Detected language from transcription.</summary>
    public string? DetectedLanguage { get; init; }

    /// <summary>Plugin post-processors to include in the pipeline. Each delegate captures its own context.</summary>
    public IReadOnlyList<PluginPostProcessor>? PluginPostProcessors { get; init; }

    /// <summary>Returns and clears the failure the last step reported while still returning text, or null.</summary>
    public Func<string?>? TakeReportedFailure { get; init; }

    /// <summary>Callback to report status updates (e.g. "AI Processing...", "Translating...").</summary>
    public Func<string, Task>? StatusCallback { get; init; }

    /// <summary>Invoked after each step with its name, wall-clock duration, and whether it succeeded.</summary>
    public Action<string, TimeSpan, bool>? StepCompleted { get; init; }
}

/// <summary>A plugin post-processor with its priority; context is captured in the delegate closure.</summary>
public sealed record PluginPostProcessor(
    int Priority,
    Func<string, CancellationToken, Task<string>> ProcessAsync
);

/// <summary>Result from the post-processing pipeline.</summary>
public sealed record PostProcessingResult
{
    /// <summary>The fully processed text.</summary>
    public required string Text { get; init; }

    /// <summary>The spoken commands taken off the text, or null when they were not looked for.</summary>
    public VoiceCommandParseResult? VoiceCommands { get; init; }

    /// <summary>Execution details for each pipeline step that ran.</summary>
    public IReadOnlyList<PostProcessingStepResult> Steps { get; init; } = [];
}

public static class PostProcessingStepNames
{
    public const string ShortUtterancePunctuation = "ShortUtterancePunctuation";
    public const string SpokenFormatting = "SpokenFormatting";
    public const string SpokenCommands = "SpokenCommands";
    public const string SpokenPunctuation = "SpokenPunctuation";
    public const string VoiceCommands = "VoiceCommands";
    public const string NumberNormalization = "NumberNormalization";
    public const string Formatting = "Formatting";
    public const string Cleanup = "Cleanup";
    public const string Llm = "LLM";
    public const string Snippets = "Snippets";
    public const string VocabularyBoosting = "VocabularyBoosting";
    public const string OutputVariant = "OutputVariant";
    public const string TranslatedOutputVariant = "TranslatedOutputVariant";
    public const string Dictionary = "Dictionary";
    public const string Translation = "Translation";

    /// <summary>
    ///     Prefix of the synthesized step name for plugin post-processors, which
    ///     are reported as <c>Plugin(&lt;priority&gt;)</c>.
    /// </summary>
    public const string PluginPrefix = "Plugin(";
}

public sealed record PostProcessingStepResult(
    string Name,
    bool Changed,
    bool Succeeded = true,
    string? ErrorMessage = null
);