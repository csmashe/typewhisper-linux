using System.Diagnostics;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.Linux.Services.Vocabulary;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Linux.Services;

public interface IFileTranscriptionProcessor
{
    Task<FileTranscriptionProcessResult> ProcessAsync(
        string filePath,
        Action<FileTranscriptionProcessProgress> onProgress,
        FileTranscriptionProcessOptions? options,
        CancellationToken cancellationToken
    );
}

public sealed record FileTranscriptionProcessOptions(
    string? EngineId = null,
    string? ModelId = null,
    string? Language = null,
    TranscriptionTask? Task = null,
    IReadOnlyList<string>? LanguageHints = null,
    bool LabelSpeakers = false
);

public sealed record FileTranscriptionProcessProgress(
    FileTranscriptionQueueItemStatus Status,
    string StatusText
);

/// <param name="SpeakerLabelError">Why a requested speaker labelling left the text unlabelled, else null.</param>
public sealed record FileTranscriptionProcessResult(
    TranscriptionResult RawResult,
    string ProcessedText,
    string? SpeakerLabelError = null
);

public sealed class FileTranscriptionProcessor(
    ModelManagerService modelManager,
    ISettingsService settings,
    AudioFileService audioFile,
    IDictionaryService dictionary,
    IVocabularyBoostingService vocabularyBoosting,
    IVocabularyRescoringService vocabularyRescoring,
    IPostProcessingPipeline pipeline
) : IFileTranscriptionProcessor
{
    // An explicit language wins; a supplied list is the caller's snapshot even when empty (that
    // means automatic), and only an absent list falls back to the settings at processing time.
    internal static IReadOnlyList<string> ResolveLanguageHints(
        FileTranscriptionProcessOptions? options,
        AppSettings currentSettings
    )
    {
        if (!string.IsNullOrWhiteSpace(options?.Language))
        {
            return AppSettings.NormalizeLanguageHints([options.Language]);
        }

        return options?.LanguageHints is { } snapshot
            ? AppSettings.NormalizeLanguageHints(snapshot)
            : currentSettings.GetLanguageHints();
    }

    public async Task<FileTranscriptionProcessResult> ProcessAsync(
        string filePath,
        Action<FileTranscriptionProcessProgress> onProgress,
        FileTranscriptionProcessOptions? options,
        CancellationToken cancellationToken
    )
    {
        onProgress(
            new FileTranscriptionProcessProgress(
                FileTranscriptionQueueItemStatus.Loading,
                "Loading audio..."
            )
        );

        var modelId = ResolveModelId(options);
        if (string.IsNullOrWhiteSpace(modelId))
        {
            throw new InvalidOperationException("No transcription model loaded.");
        }

        var task =
            options?.Task
            ?? (
                settings.Current.TranscriptionTask == "translate"
                    ? TranscriptionTask.Translate
                    : TranscriptionTask.Transcribe
            );
        // Ahead of decoding, so a refused task costs nothing.
        if (task == TranscriptionTask.Translate && modelManager.GetTranslationRejection(modelId) is { } rejection)
        {
            throw new InvalidOperationException(rejection);
        }

        // Checked before the transcription so a missing model does not cost a whole run.
        var diarizer = options?.LabelSpeakers == true ? RequireDiarizer() : null;

        // Decode audio before acquiring the lease — ffmpeg shells out and must
        // not monopolize the global model lock while no transcription runs.
        var wav = await audioFile.LoadAudioAsWavAsync(filePath, cancellationToken);

        onProgress(
            new FileTranscriptionProcessProgress(
                FileTranscriptionQueueItemStatus.Transcribing,
                "Transcribing..."
            )
        );

        var currentSettings = settings.Current;
        var languageHints = ResolveLanguageHints(options, currentSettings);
        var languageSelection = LanguageSelectionResolver.ResolvePrimary(languageHints);
        string? configuredLanguage;

        var startedAt = DateTime.UtcNow;

        // Narrow the lease scope to TranscribeAsync only. Holding it through
        // the post-processing pipeline would block a concurrent dictation or
        // watch-folder transcription from loading a different model.
        PluginTranscriptionResult pluginResult;
        bool engineSupportsTranslation;
        string engineProviderId;
        string? engineModelId;
        await using (
            var lease = await modelManager.AcquireTranscriptionAsync(
                modelId,
                cancellationToken: cancellationToken
            )
        )
        {
            engineSupportsTranslation = lease.Plugin.SupportsTranslation;
            engineProviderId = lease.Plugin.ProviderId;
            engineModelId = lease.Plugin.SelectedModelId;
            (languageSelection, languageHints) = lease.Plugin.ResolveEffectiveLanguage(
                languageSelection,
                languageHints
            );
            configuredLanguage = languageSelection.LanguageTag;
            pluginResult = await lease.Plugin.TranscribeAsync(
                wav,
                languageSelection,
                languageHints,
                task == TranscriptionTask.Translate,
                TranscriptionPromptComposer.ForDictation(lease.Plugin, dictionary.GetEnabledTerms()),
                cancellationToken
            );
        }

        if (!currentSettings.TranscribeShortQuietClipsAggressively)
        {
            pluginResult = TerminalHallucinationTrimmer.Trim(pluginResult);
        }

        // An engine that ignores the translate task returns source-language text; reporting
        // Translate downstream would make number normalization treat it as English.
        var effectiveTask =
            task == TranscriptionTask.Translate && engineSupportsTranslation
                ? TranscriptionTask.Translate
                : TranscriptionTask.Transcribe;

        // Token timings align against the engine text, so rescoring precedes spelling
        // normalization; the pipeline normalizes the refined text itself.
        var translate = task == TranscriptionTask.Translate;
        var rescoreEligible = vocabularyRescoring.IsEligible(
            pluginResult.TokenTimings,
            translate,
            engineProviderId,
            engineModelId
        );
        string? rescoredText = null;
        IReadOnlyList<VocabularyReplacement> rescoreReplacements = [];
        if (rescoreEligible)
        {
            var refined = await vocabularyRescoring.RefineAsync(
                new VocabularyRescoringInput(
                    Guid.NewGuid(),
                    pluginResult.Text,
                    wav,
                    pluginResult.TokenTimings,
                    translate,
                    engineProviderId,
                    engineModelId
                ),
                cancellationToken
            );
            rescoredText = refined.Text;
            rescoreReplacements = refined.Replacements;
            // The service re-checks eligibility; a model or settings change in between
            // must not leave the text booster disabled as well.
            rescoreEligible = refined.Eligible;
        }

        var result = new TranscriptionResult
        {
            Text = pluginResult.Text,
            DetectedLanguage = pluginResult.DetectedLanguage,
            Duration = pluginResult.DurationSeconds,
            ProcessingTime = (DateTime.UtcNow - startedAt).TotalSeconds,
            NoSpeechProbability = pluginResult.NoSpeechProbability,
            Segments = pluginResult
                .Segments.Select(segment => new TranscriptionSegment(
                    segment.Text,
                    segment.Start,
                    segment.End
                )
                {
                    NoSpeechProbability = segment.NoSpeechProbability,
                })
                .ToArray(),
        };

        // Segments feed subtitle export and never pass through the pipeline.
        result = EnglishOutputNormalizationService.NormalizeResult(result, currentSettings.EnglishOutputVariant, effectiveTask, configuredLanguage, configuredLanguageCandidates: languageHints);
        result = GermanOutputNormalizationService.NormalizeResult(result, currentSettings.GermanOutputVariant, effectiveTask, configuredLanguage, configuredLanguageCandidates: languageHints);

        var pipelineOptions = new PipelineOptions
        {
            VocabularyBooster = !rescoreEligible && currentSettings.VocabularyBoostingEnabled
                ? vocabularyBoosting.Apply
                : null,
            DictionaryCorrector = dictionary.ApplyCorrections,
            TranscriptionTask = effectiveTask,
            DetectedLanguage = result.DetectedLanguage,
            ConfiguredLanguage = configuredLanguage,
            ConfiguredLanguageCandidates = languageHints,
            TranscriptionNumberNormalizationEnabled =
                currentSettings.TranscriptionNumberNormalizationEnabled,
            EnglishOutputVariant = currentSettings.EnglishOutputVariant,
            GermanOutputVariant = currentSettings.GermanOutputVariant,
            ShortUtterancePunctuationEnabled = currentSettings.ShortUtterancePunctuationEnabled,
        };

        string? speakerLabelError = null;
        // Silence has no words to label.
        if (diarizer is not null && !string.IsNullOrWhiteSpace(pluginResult.Text))
        {
            // Engines without segments, such as Parakeet, still time their tokens; words carry the labels then.
            var timed = result.Segments.Count > 0
                ? result.Segments
                : SpeakerAttribution.Words(
                    pluginResult.TokenTimings.Select(token => new TranscriptionSegment(token.Text, token.StartSeconds, token.EndSeconds)).ToArray()
                );
            if (timed.Count == 0)
            {
                Trace.WriteLine("[FileTranscription] No speaker labels: the engine reported no segment or token timing.");
                speakerLabelError = Loc.Instance["FileTranscription.SpeakerLabelsNoTiming"];
            }
            else if (!SpeakerAttribution.Covers(timed, result.Segments.Count > 0 ? result.Text : pluginResult.Text))
            {
                Trace.WriteLine("[FileTranscription] No speaker labels: the engine's timing leaves part of the text untimed.");
                speakerLabelError = Loc.Instance["FileTranscription.SpeakerLabelsNoTiming"];
            }
            else
            {
                onProgress(
                    new FileTranscriptionProcessProgress(
                        FileTranscriptionQueueItemStatus.Transcribing,
                        Loc.Instance["FileTranscription.LabellingSpeakers"]
                    )
                );
                IReadOnlyList<TranscriptionSegment>? labelled = null;
                try
                {
                    labelled = await LabelSpeakersAsync(diarizer, timed, result.DetectedLanguage, wav, cancellationToken);
                }
                // A failed diarization must not throw away the finished transcription.
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    Trace.WriteLine($"[FileTranscription] No speaker labels: diarization failed: {ex.Message}");
                    speakerLabelError = ex.Message;
                }

                // Without any speech turn there is nothing to label; the regular transcript stays.
                if (labelled is not null && labelled.Any(segment => segment.Speaker is not null))
                {
                    // Acoustic rescoring refines the engine text; its replacements move onto the labelled
                    // words, else the text booster stands in for it.
                    var refined = rescoreEligible && result.Segments.Count == 0
                        ? SpeakerAttribution.Replace(
                            labelled,
                            pluginResult.Text,
                            rescoreReplacements.Select(replacement => (replacement.Start, replacement.Length, replacement.Term)).ToArray()
                        )
                        : null;
                    if (result.Segments.Count > 0)
                    {
                        result = result with { Segments = labelled };
                    }

                    var speakerOptions = refined is not null
                        ? pipelineOptions
                        : pipelineOptions with
                        {
                            VocabularyBooster = currentSettings.VocabularyBoostingEnabled ? vocabularyBoosting.Apply : null,
                        };
                    return new FileTranscriptionProcessResult(
                        result,
                        await SpeakerTranscriptAsync(refined ?? labelled, speakerOptions, cancellationToken)
                    );
                }

                speakerLabelError ??= Loc.Instance["FileTranscription.SpeakerLabelsNoVoices"];
            }
        }

        var pipelineResult = await pipeline.ProcessAsync(
            rescoredText ?? result.Text,
            pipelineOptions,
            cancellationToken
        );

        return new FileTranscriptionProcessResult(result, pipelineResult.Text, speakerLabelError);
    }

    // Runs after the transcription lease ends, so a dictation can load its model meanwhile.
    private static async Task<IReadOnlyList<TranscriptionSegment>> LabelSpeakersAsync(
        IAudioDiarizationProvider diarizer,
        IReadOnlyList<TranscriptionSegment> timed,
        string? language,
        byte[] wav,
        CancellationToken cancellationToken
    )
    {
        // Off the UI thread: decoding and labelling scale with the recording's length.
        var samples = await Task.Run(() => PcmWav.ToMonoSamples16K(wav), cancellationToken);
        var diarization = await diarizer.DiarizeAsync(
            new PluginDiarizationRequest(samples) { Language = language },
            null,
            cancellationToken
        );
        var turns = diarization
            .Turns.Select(turn => new SpeakerTurn(turn.SpeakerLabel, turn.Start, turn.End))
            .ToArray();
        return await Task.Run(
            () => SpeakerAttribution.Label(timed, turns, number => Loc.Instance.GetString("FileTranscription.SpeakerLabel", number)),
            cancellationToken
        );
    }

    private IAudioDiarizationProvider RequireDiarizer() =>
        modelManager.PluginManager.DiarizationProviders.FirstOrDefault(candidate =>
            candidate.AreDiarizationModelsInstalled
        ) ?? throw new InvalidOperationException(Loc.Instance["FileTranscription.SpeakerModelMissing"]);

    // Built from the timed text, so each speaker's paragraph goes through the pipeline on its own.
    private async Task<string> SpeakerTranscriptAsync(
        IReadOnlyList<TranscriptionSegment> segments,
        PipelineOptions pipelineOptions,
        CancellationToken cancellationToken
    )
    {
        var paragraphs = new List<string>();
        foreach (var paragraph in SpeakerAttribution.Paragraphs(segments))
        {
            var text = (await pipeline.ProcessAsync(paragraph.Text, pipelineOptions, cancellationToken)).Text.Trim();
            if (text.Length > 0)
            {
                paragraphs.Add(paragraph.Speaker is null ? text : $"{paragraph.Speaker}: {text}");
            }
        }

        return string.Join("\n\n", paragraphs);
    }

    private string? ResolveModelId(FileTranscriptionProcessOptions? options)
    {
        if (
            !string.IsNullOrWhiteSpace(options?.ModelId)
            && ModelManagerService.IsPluginModel(options.ModelId)
        )
        {
            return options.ModelId;
        }

        if (!string.IsNullOrWhiteSpace(options?.EngineId))
        {
            var engine = modelManager.PluginManager.TranscriptionEngines.FirstOrDefault(candidate =>
                string.Equals(
                    candidate.ProviderId,
                    options.EngineId,
                    StringComparison.OrdinalIgnoreCase
                )
                || string.Equals(
                    candidate.PluginId,
                    options.EngineId,
                    StringComparison.OrdinalIgnoreCase
                )
            );
            if (engine is null)
            {
                throw new InvalidOperationException(
                    $"Unknown transcription engine: {options.EngineId}"
                );
            }

            var model = string.IsNullOrWhiteSpace(options.ModelId)
                ? engine.SelectedModelId ?? (engine.TranscriptionModels.Count > 0 ? engine.TranscriptionModels[0] : null)?.Id
                : options.ModelId;
            if (
                string.IsNullOrWhiteSpace(model)
                || engine.TranscriptionModels.All(candidate => candidate.Id != model)
            )
            {
                throw new InvalidOperationException(
                    $"Unknown model for engine {options.EngineId}: {options.ModelId}"
                );
            }

            return ModelManagerService.GetPluginModelId(engine.GetTranscriptionSelectionId(), model);
        }

        if (string.IsNullOrWhiteSpace(options?.ModelId))
        {
            return settings.Current.SelectedModelId;
        }

        // A bare model id is no longer globally unique: multiple engines/profiles
        // can advertise the same id. Don't silently route to the first match —
        // require the caller to disambiguate with an explicit engine.
        var matches = modelManager
            .PluginManager.TranscriptionEngines.Where(candidate =>
                candidate.TranscriptionModels.Any(model => model.Id == options.ModelId)
            )
            .ToList();
        return matches.Count switch
        {
            0 => throw new InvalidOperationException(
                $"Unknown transcription model: {options.ModelId}"
            ),
            > 1 => throw new InvalidOperationException(
                $"Ambiguous transcription model '{options.ModelId}': provided by multiple engines. "
                    + "Specify the engine explicitly or use the full plugin-qualified model id."
            ),
            _ => ModelManagerService.GetPluginModelId(matches[0].GetTranscriptionSelectionId(), options.ModelId),
        };
    }
}
