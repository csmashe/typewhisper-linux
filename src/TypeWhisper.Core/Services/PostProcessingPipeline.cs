using System.Diagnostics;
using System.Text.RegularExpressions;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services.NumberNormalization;

namespace TypeWhisper.Core.Services;

/// <summary>
///     Priority-based post-processing pipeline. Steps run in ascending priority order:
///     ShortUtterancePunctuation=40 (only when disabled),
///     SpokenFormatting=50 (fallback) or SpokenCommands=50, SpokenPunctuation=60, NumberNormalization=100, VoiceCommands=110, Formatting=150,
///     Cleanup=250, LLM=300, Snippets=500, VocabularyBoosting=550, OutputVariant=575,
///     Dictionary=600, Translation=900, TranslatedOutputVariant=950.
///     Plugin post-processors insert at their own declared priority.
/// </summary>
public sealed partial class PostProcessingPipeline : IPostProcessingPipeline
{
    private const int ShortUtterancePunctuationPriority = 40;
    private const int SpokenCommandsPriority = 50;
    private const int SpokenPunctuationPriority = 60;
    private const int NumberNormalizationPriority = 100;
    // After the steps that only tidy the spoken words, before any that can write new ones.
    private const int VoiceCommandsPriority = 110;
    private const int FormattingPriority = 150;
    private const int CleanupPriority = 250;
    private const int LlmPriority = 300;
    private const int SnippetPriority = 500;
    private const int VocabularyBoostingPriority = 550;
    private const int OutputVariantPriority = 575;
    private const int DictionaryPriority = 600;
    private const int TranslationPriority = 900;
    private const int TranslatedOutputVariantPriority = 950;

    public async Task<PostProcessingResult> ProcessAsync(
        string rawText,
        PipelineOptions options,
        CancellationToken ct = default
    )
    {
        if (options is { RequireLlmSuccess: true, LlmHandler: null })
        {
            throw new InvalidOperationException(
                "Required LLM post-processing is not configured."
            );
        }

        if (options.RequireTranslationSuccess
            && (options.TranslationHandler is null
                || string.IsNullOrWhiteSpace(options.TranslationTarget)))
        {
            throw new InvalidOperationException(
                "Required translation is not configured."
            );
        }

        VoiceCommandParseResult? voiceCommands = null;
        var steps = BuildSteps(options, result => voiceCommands = result);
        var text = rawText;
        var stepResults = new List<PostProcessingStepResult>();

        foreach (var (_, name, executor) in steps)
        {
            ct.ThrowIfCancellationRequested();
            var stepStopwatch = Stopwatch.StartNew();
            try
            {
                var before = text;
                text = await executor(text, ct);
                var reportedFailure = options.TakeReportedFailure?.Invoke();
                stepResults.Add(
                    new PostProcessingStepResult(
                        name,
                        !string.Equals(before, text, StringComparison.Ordinal),
                        reportedFailure is null,
                        reportedFailure
                    )
                );
                ReportStepCompleted(options, name, stepStopwatch.Elapsed, reportedFailure is null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Debug.WriteLine(
                    $"PostProcessingPipeline: Step '{name}' failed: {ex.Message}"
                );
                // Discarded so it isn't counted against the next step.
                options.TakeReportedFailure?.Invoke();
                stepResults.Add(
                    new PostProcessingStepResult(
                        name,
                        false,
                        false,
                        ex.Message
                    )
                );
                ReportStepCompleted(options, name, stepStopwatch.Elapsed, false);
                if ((name == PostProcessingStepNames.Llm && options.RequireLlmSuccess)
                    || (name == PostProcessingStepNames.Translation && options.RequireTranslationSuccess))
                {
                    throw;
                }
                // Continue on current text so one failing step doesn't break the whole pipeline.
            }

            // Nothing but a command was said, so there is nothing to clean up, answer or translate.
            if (voiceCommands is not null && string.IsNullOrWhiteSpace(voiceCommands.Text))
            {
                break;
            }
        }

        return new PostProcessingResult { Text = text, VoiceCommands = voiceCommands, Steps = stepResults };
    }

    // A throwing observer must not be mistaken for a failed step (which would record the step twice).
    private static void ReportStepCompleted(PipelineOptions options, string name, TimeSpan elapsed, bool succeeded)
    {
        try
        {
            options.StepCompleted?.Invoke(name, elapsed, succeeded);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"PostProcessingPipeline: StepCompleted observer failed for '{name}': {ex.Message}");
        }
    }

    /// <summary>
    ///     Converts "new paragraph"/"new line"/"newline" into literal line breaks.
    ///     Deterministic because LLMs don't reliably honor these verbal commands.
    ///     Caveat: also fires when the phrase is literal content (e.g. "a new line of code").
    /// </summary>
    private static string NormalizeSpokenLineBreaks(string text, PipelineOptions options)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        text = NewParagraphRegex().Replace(text, "\n\n");
        text = NewLineRegex().Replace(text, "\n");
        return options.AutomaticSpokenFormatter?.Invoke(text, SpokenFormattingRuleCategory.Structural) ?? text;
    }

    /// <summary>
    ///     Converts "question mark" and "exclamation point/mark" to <c>?</c>/<c>!</c>.
    ///     Deterministic because the fine-tuned model and STT engine are both intermittent on these.
    ///     Caveat: also fires when the phrase is literal content (same trade-off as
    ///     <see cref="NormalizeSpokenLineBreaks" />). Whitespace cleanup is local to each replacement.
    /// </summary>
    private static string NormalizeSpokenPunctuation(string text, PipelineOptions options)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        text = QuestionMarkRegex().Replace(text, "? ");
        text = ExclamationRegex().Replace(text, "! ");
        text = TrailingInsertedSpaceRegex().Replace(text, "$1");
        return options.AutomaticSpokenFormatter?.Invoke(text, SpokenFormattingRuleCategory.Punctuation) ?? text;
    }

    private static List<(
        int Priority,
        string Name,
        Func<string, CancellationToken, Task<string>> Execute
        )> BuildSteps(PipelineOptions options, Action<VoiceCommandParseResult> onVoiceCommands)
    {
        var steps = new List<(int, string, Func<string, CancellationToken, Task<string>>)>();

        // Runs before every other step so the strip sees the model's raw one- or two-word output.
        if (!options.ShortUtterancePunctuationEnabled)
        {
            steps.Add(
                (
                    ShortUtterancePunctuationPriority,
                    PostProcessingStepNames.ShortUtterancePunctuation,
                    (text, _) => Task.FromResult(
                        ShortUtterancePunctuationService.NormalizeText(text, punctuationEnabled: false)
                    )
                )
            );
        }

        // FallbackOnly replaces both legacy passes.
        if (options.SpokenFormatter is { } spokenFormatter)
        {
            steps.Add((SpokenCommandsPriority, PostProcessingStepNames.SpokenFormatting,
                (text, _) => Task.FromResult(spokenFormatter(text))));
        }

        // Spoken line-break commands run first so the LLM sees real breaks, not the words.
        if (options.SpokenFormatter is null && options.NormalizeSpokenLineBreaks)
        {
            steps.Add(
                (
                    SpokenCommandsPriority,
                    PostProcessingStepNames.SpokenCommands,
                    (text, _) => Task.FromResult(NormalizeSpokenLineBreaks(text, options))
                )
            );
        }

        // Spoken punctuation runs right after line breaks so symbols reach the LLM, not words.
        if (options.SpokenFormatter is null && options.NormalizeSpokenPunctuation)
        {
            steps.Add(
                (
                    SpokenPunctuationPriority,
                    PostProcessingStepNames.SpokenPunctuation,
                    (text, _) => Task.FromResult(NormalizeSpokenPunctuation(text, options))
                )
            );
        }

        if (options.VoiceCommandParser is { } voiceCommandParser)
        {
            steps.Add(
                (
                    VoiceCommandsPriority,
                    PostProcessingStepNames.VoiceCommands,
                    (text, _) =>
                    {
                        var result = voiceCommandParser(text);
                        onVoiceCommands(result);
                        return Task.FromResult(result.Text);
                    }
                )
            );
        }

        // Spoken numbers ("twenty three") become digits ("23") after spoken command/punctuation
        // handling and before app formatting. Runs deterministically instead of relying on the LLM.
        steps.Add(
            (
                NumberNormalizationPriority,
                PostProcessingStepNames.NumberNormalization,
                (text, _) => Task.FromResult(
                    TranscriptionNumberNormalizationService.NormalizeText(
                        text,
                        options.TranscriptionTask,
                        options.DetectedLanguage,
                        options.ConfiguredLanguage,
                        options.ConfiguredLanguageCandidates,
                        options.TranscriptionNumberNormalizationEnabled
                    )
                )
            )
        );

        if (options.AppFormatter is not null)
        {
            var processName = options.TargetProcessName;
            steps.Add(
                (
                    FormattingPriority,
                    PostProcessingStepNames.Formatting,
                    (text, _) => Task.FromResult(options.AppFormatter(text, processName))
                )
            );
        }

        if (options.PluginPostProcessors is { Count: > 0 } processors)
        {
            // ReSharper disable once LoopCanBeConvertedToQuery
            foreach (var processor in processors)
            {
                steps.Add(
                    (
                        processor.Priority,
                        $"{PostProcessingStepNames.PluginPrefix}{processor.Priority})",
                        async (text, ct) => EdgeLineBreaks.DropAdded(text, await processor.ProcessAsync(text, ct))
                    )
                );
            }
        }

        if (options.CleanupHandler is not null)
        {
            steps.Add((CleanupPriority, PostProcessingStepNames.Cleanup, options.CleanupHandler));
        }

        if (options.LlmHandler is not null)
        {
            steps.Add(
                (
                    LlmPriority,
                    PostProcessingStepNames.Llm,
                    async (text, ct) =>
                    {
                        if (options.StatusCallback is not null)
                        {
                            await options.StatusCallback("AI");
                        }

                        return EdgeLineBreaks.DropAdded(text, await options.LlmHandler(text, ct));
                    }
                )
            );
        }

        if (options.SnippetExpander is not null)
        {
            steps.Add(
                (
                    SnippetPriority,
                    PostProcessingStepNames.Snippets,
                    (text, _) => Task.FromResult(options.SnippetExpander(text))
                )
            );
        }

        if (options.VocabularyBooster is not null)
        {
            steps.Add(
                (
                    VocabularyBoostingPriority,
                    PostProcessingStepNames.VocabularyBoosting,
                    (text, _) => Task.FromResult(options.VocabularyBooster(text))
                )
            );
        }

        if (options.EnglishOutputVariant != EnglishOutputVariant.AsTranscribed
            || options.GermanOutputVariant != GermanOutputVariant.AsTranscribed)
        {
            // Before the dictionary so a user correction can override a spelling rewrite; the text is
            // still in the source language here, so no translation target is passed.
            steps.Add(
                (
                    OutputVariantPriority,
                    PostProcessingStepNames.OutputVariant,
                    (text, _) => Task.FromResult(ApplyOutputVariants(text, options, translationTarget: null))
                )
            );
        }

        if (options.DictionaryCorrector is not null)
        {
            steps.Add(
                (
                    DictionaryPriority,
                    PostProcessingStepNames.Dictionary,
                    (text, _) => Task.FromResult(options.DictionaryCorrector(text))
                )
            );
        }

        // ReSharper disable once InvertIf -- inverting would duplicate the ordered return (and the
        // comment explaining it) into both branches.
        if (
            options.TranslationHandler is not null
            && !string.IsNullOrWhiteSpace(options.TranslationTarget)
        )
        {
            var detectedLang = options.DetectedLanguage;
            var effectiveLang = options.EffectiveSourceLanguage;
            var targetLang = options.TranslationTarget;
            var translated = false;

            steps.Add(
                (
                    TranslationPriority,
                    PostProcessingStepNames.Translation,
                    async (text, ct) =>
                    {
                        var sourceLang = detectedLang ?? effectiveLang ?? "auto";
                        if (TranslationLanguageCode.IsSame(sourceLang, targetLang))
                        {
                            return text;
                        }

                        if (options.StatusCallback is not null)
                        {
                            await options.StatusCallback("Translation");
                        }

                        var result = await options.TranslationHandler(text, sourceLang, targetLang, ct);
                        translated = true;
                        return EdgeLineBreaks.DropAdded(text, result);
                    }
                )
            );

            // Only text the translator actually produced is respelled here; when the source already
            // matched the target the dictionary's earlier corrections must stand.
            if (options.EnglishOutputVariant != EnglishOutputVariant.AsTranscribed
                || options.GermanOutputVariant != GermanOutputVariant.AsTranscribed)
            {
                steps.Add(
                    (
                        TranslatedOutputVariantPriority,
                        PostProcessingStepNames.TranslatedOutputVariant,
                        (text, _) => Task.FromResult(
                            translated ? ApplyOutputVariants(text, options, targetLang) : text
                        )
                    )
                );
            }
        }

        // Stable order by priority: List.Sort is unstable, so a plugin sharing a built-in
        // priority (e.g. 100) could run before or after the built-in step nondeterministically.
        // OrderBy is a stable sort, so equal priorities keep insertion order (built-ins first).
        return steps.OrderBy(static step => step.Item1).ToList();
    }

    private static string ApplyOutputVariants(string text, PipelineOptions options, string? translationTarget)
    {
        text = EnglishOutputNormalizationService.NormalizeText(
            text,
            options.EnglishOutputVariant,
            options.TranscriptionTask,
            options.DetectedLanguage,
            options.ConfiguredLanguage,
            options.ConfiguredLanguageCandidates,
            translationTarget
        );

        return GermanOutputNormalizationService.NormalizeText(
            text,
            options.GermanOutputVariant,
            options.TranscriptionTask,
            options.DetectedLanguage,
            options.ConfiguredLanguage,
            options.ConfiguredLanguageCandidates,
            translationTarget
        );
    }

    // STT renders spoken commands inconsistently ("new line", "New Line.", "newline") and
    // often pads them with stray punctuation. These patterns absorb the command plus
    // surrounding spaces/punctuation while preserving preceding sentence punctuation
    // ("Club?\nShould"). "new paragraph" must come before "new line" so the longer phrase wins.
    [GeneratedRegex(@"[ \t]*\bnew\s+paragraph\b[ \t]*[.,;:!?]?[ \t]*", RegexOptions.IgnoreCase)]
    private static partial Regex NewParagraphRegex();

    [GeneratedRegex(@"[ \t]*\b(?:new\s+line|newline)\b[ \t]*[.,;:!?]?[ \t]*", RegexOptions.IgnoreCase)]
    private static partial Regex NewLineRegex();

    // Only high-confidence spoken-punctuation phrases: "question mark" and
    // "exclamation point/mark" are almost never literal content, so deterministic
    // conversion is safe. "period"/"comma"/"colon"/"dash" are common content words
    // so we leave those to the fine-tuned LLM. Whitespace handling is LOCAL to the
    // match — indentation and code snippets elsewhere in the transcript are untouched.
    [GeneratedRegex(@"[ \t]*\bquestion\s+mark\b[ \t]*[.!?]*[ \t]*", RegexOptions.IgnoreCase)]
    private static partial Regex QuestionMarkRegex();

    [GeneratedRegex(@"[ \t]*\bexclamation\s+(?:point|mark)\b[ \t]*[.!?]*[ \t]*", RegexOptions.IgnoreCase)]
    private static partial Regex ExclamationRegex();

    // Removes the trailing space we insert after ?/! when it lands at end-of-text/line.
    // Matches only "?/!" + one space + newline/end, leaving other whitespace intact.
    [GeneratedRegex(@"([?!]) (?=\n|$)")]
    private static partial Regex TrailingInsertedSpaceRegex();
}
