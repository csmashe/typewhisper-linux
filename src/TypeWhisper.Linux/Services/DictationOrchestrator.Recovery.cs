using System.Diagnostics;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Linux.Services;

public sealed partial class DictationOrchestrator
{
    internal static async Task<string> CompleteCleanupAsync(
        LlmCleanupService cleanup, PromptProcessingService prompts, LiveCleanupDraft? draft,
        string text, CleanupLevel level, LlmCallCapture? capture,
        Func<string, Task>? status, CancellationToken token, string? referenceContext = null,
        Action? referenceContextSent = null, Action? fellBackToLight = null)
    {
        // ReSharper disable once InvertIf -- inverting would duplicate the final cleanup call below.
        if (draft is not null)
        {
            try
            {
                string? provider = null;
                try { provider = prompts.GetCleanupProviderSelection(); }
                catch (PluginRequestException) { /* Final cleanup reports configuration errors. */ }
                if (string.IsNullOrWhiteSpace(referenceContext) && draft.MatchesFinal(level, provider))
                {
                    // Only waiting for speculative work is bounded. A miss gets ordinary
                    // final cleanup with no deadline and no shared provider gate.
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
                    budget.CancelAfter(TimeSpan.FromSeconds(5));
                    try
                    {
                        var reused = await draft.ReuseAsync(text, capture, budget.Token);
                        if (reused is not null)
                        {
                            Trace.WriteLine("[LiveCleanup] Reused matching draft for final cleanup.");
                            return reused;
                        }
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                }
            }
            finally { draft.Dispose(); }
        }
        return await cleanup.CleanAsync(text, level, status, capture, ct: token,
            referenceContext: referenceContext, referenceContextSent: referenceContextSent,
            fellBackToLight: fellBackToLight);
    }

    private readonly Lock _recoveryLock = new();
    private CancellationTokenSource? _recoveryCts;
    private TaskCompletionSource? _recoveryCompletion;

    private PipelineOptions BuildPipelineOptions(
        RecordingContext context,
        double duration,
        string? formattingLanguage,
        string? translationSourceLanguage,
        string? configuredLanguage,
        IReadOnlyList<string> languageHints,
        bool translate,
        bool engineSupportsTranslation,
        bool usedPreviewFallback,
        bool skipVocabularyBooster,
        string engineProviderId,
        string? engineModelId,
        List<(string Name, TimeSpan Elapsed)>? stepTimings = null,
        bool recordUsage = true,
        List<Action>? usageOnDelivery = null
    )
    {
        string? reportedFailure = null;
        var pipelineContext = new PostProcessingContext
        {
            SourceLanguage = formattingLanguage,
            ActiveAppName = context.AppTitle,
            ActiveAppProcessName = context.AppProcess,
            ProfileName = context.Profile?.Name,
            AudioDurationSeconds = duration,
            ReportFailure = message =>
            {
                reportedFailure = message;
                context.ReportedFailures.Enqueue(message);
            },
        };

        var promptAction = ResolvePromptAction(context);
        if (context.Profile is not null)
        {
            Trace.WriteLine(
                $"[Dictation] Matched profile '{context.Profile.Name}' "
                + $"(process='{context.AppProcess ?? "<unknown>"}', "
                + $"url='{context.AppUrl ?? "<unknown>"}', "
                + $"promptAction='{promptAction?.Name ?? "<none>"}')."
            );
        }

        var translationTarget =
            context.Profile?.TranslationTarget ?? _settings.Current.TranslationTargetLanguage;
        // With usageOnDelivery the counts wait there until the text can no longer be cancelled.
        var recordUsageNow = recordUsage && usageOnDelivery is null;
        Func<string, string> applyCorrections = _settings.Current.TargetAppCorrectionLearningEnabled
            ? text => _dictionary.ApplyCorrections(text, context.CorrectionTrace = new DictionaryCorrectionTrace())
            : _dictionary.ApplyCorrections;
        var cleanupLevel = ResolveCleanupLevel(context, promptAction);
        var referenceContext = BuildReferenceContext(context);

        var pluginProcessors = _models
            .PluginManager.PostProcessors.Select(processor => new PluginPostProcessor(
                processor.Priority,
                (text, token) => processor.ProcessAsync(text, pipelineContext, token)
            ))
            .ToList();

        return BuildPreCleanupOptions(context, formattingLanguage, configuredLanguage,
            languageHints, translate, engineSupportsTranslation, engineProviderId, engineModelId) with
        {
            DictionaryCorrector = SelectFinalDictionaryCorrector(
                usedPreviewFallback,
                recordUsageNow ? applyCorrections : text =>
                {
                    if (usageOnDelivery is null)
                        return _dictionary.PreviewCorrections(text);

                    // The count is saved late, but learning needs the trace as soon as the text is inserted.
                    usageOnDelivery.Add(() => _dictionary.ApplyCorrections(text));
                    return _settings.Current.TargetAppCorrectionLearningEnabled
                        ? _dictionary.PreviewCorrections(text, context.CorrectionTrace = new DictionaryCorrectionTrace())
                        : _dictionary.PreviewCorrections(text);
                }
            ),
            VoiceCommandParser = CreateVoiceCommandParser(context, usedPreviewFallback, skipVocabularyBooster),
            VocabularyBooster = !skipVocabularyBooster && _settings.Current.VocabularyBoostingEnabled
                ? _vocabularyBoosting.Apply
                : null,
            CleanupHandler =
                cleanupLevel == CleanupLevel.None
                    ? null
                    : (text, token) => CompleteCleanupAsync(
                        _cleanup, _promptProcessing, context.LiveCleanup, text, cleanupLevel,
                        context.Capture, message =>
                        {
                            ReportStatus(context, message, DictationOverlayPhase.Transcribing);
                            return Task.CompletedTask;
                        }, token, referenceContext, context.ReferenceContextUse.MarkSent,
                        context.CleanupFallback.Mark),
            SnippetExpander = text =>
            {
                usageOnDelivery?.Add(() => _snippets.ApplySnippets(text, profileId: context.Profile?.Id));
                return _snippets.ApplySnippets(text, profileId: context.Profile?.Id, recordUsage: recordUsageNow);
            },
            LlmHandler = promptAction is not null
                ? (text, token) => RunPromptActionAsync(context, promptAction, text, token)
                : null,
            RequireLlmSuccess = promptAction is not null,
            TranslationHandler = !string.IsNullOrWhiteSpace(translationTarget)
                ? (text, source, target, token) =>
                    _translation.TranslateAsync(text, source, target, context.Capture, token)
                : null,
            TranslationSourceLanguage = translationSourceLanguage ?? "auto",
            TranslationTarget = string.IsNullOrWhiteSpace(translationTarget)
                ? null
                : translationTarget,
            RequireTranslationSuccess = !string.IsNullOrWhiteSpace(translationTarget),
            EnglishOutputVariant = _settings.Current.EnglishOutputVariant,
            GermanOutputVariant = _settings.Current.GermanOutputVariant,
            PluginPostProcessors = pluginProcessors,
            TakeReportedFailure = () => Interlocked.Exchange(ref reportedFailure, null),
            StepCompleted = (name, elapsed, _) => { stepTimings?.Add((name, elapsed)); },
            StatusCallback = status =>
            {
                ReportStatus(
                    context,
                    Loc.Instance[status switch
                    {
                        "AI" => "Overlay.ProcessingPromptAction",
                        "Translation" => "Overlay.ProcessingTranslation",
                        _ => "Overlay.Processing",
                    }],
                    DictationOverlayPhase.Transcribing
                );
                return Task.CompletedTask;
            },
        };
    }

    private Func<string, VoiceCommandParseResult> CreateVoiceCommandParser(
        RecordingContext context, bool alreadyCorrected, bool skipVocabularyBooster)
    {
        var clean = ResolveCleanupLevel(context, ResolvePromptAction(context)) != CleanupLevel.None;
        var boost = !skipVocabularyBooster && _settings.Current.VocabularyBoostingEnabled;
        return text => VoiceCommandParser.ParseSpoken(
            text,
            context.Profile?.AutoEnterMode != ProfileAutoEnterMode.Never,
            words =>
            {
                words = boost ? _vocabularyBoosting.Apply(words) : words;
                return alreadyCorrected ? words : _dictionary.PreviewCorrections(words);
            },
            words => clean ? _cleanup.PrepareLiveInput(words) : words,
            (words, start) => _snippets.IsTriggerAt(words, start, context.Profile?.Id));
    }

    private PipelineOptions BuildPreCleanupOptions(RecordingContext context,
        string? postProcessingLanguage, string? configuredLanguage, IReadOnlyList<string> languageHints,
        bool translate, bool engineSupportsTranslation, string engineProviderId, string? engineModelId)
    {
        var spokenStrategy = ResolveSpokenFormattingStrategy(
            _spokenFormattingResolver, engineProviderId, engineModelId, languageHints, postProcessingLanguage,
            translate && engineSupportsTranslation, _settings.Current.SpokenFormattingStrategy);

        // The text API also works without an engine, so it can have a requested
        // language but no engine-specific formatting profile.
        var automaticLanguage = string.IsNullOrWhiteSpace(engineProviderId)
            ? SpokenFormattingLanguageNormalizer.Normalize(postProcessingLanguage)
            : spokenStrategy.LanguageCode;

        return new PipelineOptions
        {
            AutomaticSpokenFormatter = spokenStrategy.Strategy == SpokenFormattingStrategy.Automatic
                && automaticLanguage is not null and not "en"
                    ? (text, category) => _spokenFormatting.NormalizeAutomatic(text, automaticLanguage, category)
                    : null,
            NormalizeSpokenLineBreaks = spokenStrategy.Strategy != SpokenFormattingStrategy.NativeOnly,
            NormalizeSpokenPunctuation = spokenStrategy.Strategy != SpokenFormattingStrategy.NativeOnly,
            SpokenFormatter = CreateSpokenFormatter(_spokenFormatting, spokenStrategy),
            AppFormatter = AppFormatterService.Format,
            TargetProcessName = context.AppProcess,
            EffectiveSourceLanguage = postProcessingLanguage,
            DetectedLanguage = postProcessingLanguage,
            // Same rule as postProcessingLanguage above: an engine that ignores the
            // translate task returns source-language text, and reporting Translate
            // would make number normalization treat it as English.
            TranscriptionTask =
                translate && engineSupportsTranslation
                    ? TranscriptionTask.Translate
                    : TranscriptionTask.Transcribe,
            ConfiguredLanguage = configuredLanguage,
            ConfiguredLanguageCandidates = languageHints,
            TranscriptionNumberNormalizationEnabled =
                _settings.Current.TranscriptionNumberNormalizationEnabled,
            ShortUtterancePunctuationEnabled = _settings.Current.ShortUtterancePunctuationEnabled,
        };
    }

    private string ResolveTranscriptionTask(RecordingContext context) =>
        string.Equals(context.TranscriptionTaskUsed ?? context.Profile?.SelectedTask ?? _settings.Current.TranscriptionTask,
            "translate", StringComparison.OrdinalIgnoreCase) ? "translate" : "transcribe";

    private static TranscriptionRecord WithRetryTimings(
        TranscriptionRecord record, RecordingContext context, double? transcriptionSeconds, bool keepsFinalText = false)
    {
        var calls = PersistedLlmCalls(context);
        if (keepsFinalText)
        {
            // Keep the existing output's provider and timing. Inspect retains its original
            // calls and appends only the calls this failed retry was allowed to store.
            return record with
            {
                TranscriptionSeconds = transcriptionSeconds,
                LlmCalls = calls.Count == 0 ? record.LlmCalls : [.. record.LlmCalls, .. calls],
            };
        }

        var llm = LlmUsageSummary.From(context.Capture?.Calls ?? []);
        return record with
        {
            LlmCalls = calls,
            TranscriptionSeconds = transcriptionSeconds,
            LlmProvider = llm.Provider,
            LlmModel = llm.Model,
            LlmSeconds = llm.Seconds,
        };
    }

    // False only when the entry should have been saved and was not.
    private bool AddFailedHistoryRecord(
        RecordingContext context, string? wavPath, double duration, string rawText,
        TranscriptionRecordStatus status, string message, string engine, string? model,
        string? prompt = null)
    {
        if (!_settings.Current.SaveToHistoryEnabled)
            return true;

        try
        {
            return TrySaveHistoryRecord(BuildHistoryRecord(context, Guid.NewGuid().ToString(),
                context.RecordingStart == default ? DateTime.UtcNow : context.RecordingStart,
                rawText, rawText, duration, null, wavPath, engine, model) with
            {
                Status = status,
                LlmCalls = PersistedLlmCalls(context),
                FailureMessage = FailureMessageSanitizer.Sanitize(message, rawText, prompt,
                    context.StreamingFinalText, context.RecoveredPartialPreview),
            }, wavPath);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Dictation] Failed to save recovery record: {ex.GetType().Name}");
            return false;
        }
    }

    private IDisposable? KeepPendingEntry(RecordingContext context, string wavPath, double duration)
    {
        try
        {
            var settings = _settings.Current;
            var modelId = context.Profile?.TranscriptionModelOverride ?? settings.SelectedModelId;
            return SessionAudioFileService.TryKeepPendingEntry(
                wavPath,
                BuildHistoryRecord(context, Guid.NewGuid().ToString(),
                    context.RecordingStart == default ? DateTime.UtcNow : context.RecordingStart,
                    "", "", duration, null, wavPath,
                    _models.GetTranscriptionPlugin(modelId)?.ProviderId ?? "unknown", modelId) with
                {
                    Status = TranscriptionRecordStatus.TranscriptionFailed,
                    FailureMessage = Loc.Instance["History.Interrupted"],
                },
                settings
            );
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Dictation] Failed to keep a pending entry: {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>Saves an entry, or logs the failure and keeps the recording for the user.</summary>
    private bool TrySaveHistoryRecord(TranscriptionRecord record, string? wavPath)
    {
        try
        {
            _history.AddRecord(record);
            return true;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Dictation] Failed to save history record: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}");
            // The write can land and still report a failure.
            if (_history.Records.Any(existing => existing.Id == record.Id))
            {
                return true;
            }

            var recording = wavPath is null ? ""
                : SessionAudioFileService.KeepUnsavedCapture(wavPath) ? $" Its recording was kept as '{wavPath}'."
                : $" Its recording '{wavPath}' could not be protected and may be deleted when TypeWhisper closes or starts.";
            _errorLog.AddEntry(
                $"A dictation could not be saved to History ({ex.GetType().Name}).{recording}",
                ErrorCategory.Recording
            );
            return false;
        }
    }

    /// <summary>What plugins reported while the text was kept, for the user; null when nothing was.</summary>
    private static string? ReportedFailureNotice(RecordingContext context, params string?[] dictatedTexts) =>
        context.ReportedFailures.IsEmpty
            ? null
            // Redacting a short dictation, such as "script", would garble the message.
            : FailureMessageSanitizer.Sanitize(string.Join(' ', context.ReportedFailures),
                    [.. dictatedTexts.Where(text => text?.Length >= 24)])
                ?? Loc.Instance["Overlay.TextStepFailed"];

    // Added to the result already on screen, which can tell the user where the text went.
    private void ShowHistorySaveFailure(RecordingContext context)
    {
        if (!IsContextStillOwningOverlay(context))
            return;

        var message = Loc.Instance["Overlay.HistorySaveFailed"];
        SetOverlayState(
            context,
            state => state is { ShowFeedback: true, FeedbackText.Length: > 0 }
                ? state with { FeedbackText = $"{state.FeedbackText} {message}", FeedbackIsError = true }
                : FeedbackState(state, message, isError: true)
        );
    }

    private static readonly TimeSpan s_recoveryDrainBudget = TimeSpan.FromSeconds(5);

    internal async Task<bool> CancelRecoveryAndDrainAsync(TimeSpan? timeout = null)
    {
        try
        {
            Task cancellation;
            Task completion;
            lock (_recoveryLock)
            {
                cancellation = _recoveryCts?.CancelAsync() ?? Task.CompletedTask;
                completion = _recoveryCompletion?.Task ?? Task.CompletedTask;
            }
            await Task.WhenAll(cancellation, completion)
                .WaitAsync(timeout ?? s_recoveryDrainBudget).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Dictation] Recovery drain failed: {ex.GetType().Name}");
            return false;
        }
    }

    /// <summary>Sanitized failure text for display; blank exception messages fall back to a localized string.</summary>
    internal static string SanitizeForDisplay(string? message, params string?[] secrets) =>
        FailureMessageSanitizer.Sanitize(message, secrets) ?? Loc.Instance["Common.UnknownError"];

    /// <summary>
    ///     Re-runs a history record's saved capture through transcription and post-processing and
    ///     replaces that record in place with the result. The recovered text is copied to the
    ///     clipboard rather than pasted, so it can never land in whatever the user is typing in now.
    ///     Throws when the capture or the record is gone, when nothing usable comes back, or when
    ///     a dictation or another retry is already running. <paramref name="showNotice" /> gets what
    ///     plugins reported when the retry itself succeeded.
    /// </summary>
    public async Task<TranscriptionRecord> RetryFromHistoryAsync(
        string recordId, CancellationToken ct = default, Action<string>? showNotice = null)
    {
        CancellationTokenSource recoveryCts;
        TaskCompletionSource completion;
        lock (_recoveryLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_inFlightTracker.TryBeginRecovery())
                throw new InvalidOperationException(Loc.Instance["History.RetryBusy"]);
            recoveryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _recoveryCts = recoveryCts;
            _recoveryCompletion = completion;
        }
        ct = recoveryCts.Token;

        try
        {
            _cancellation.SetRetryRunning(true);
            var record = _history.Records.FirstOrDefault(candidate => candidate.Id == recordId);
            var path = _sessionAudioFiles.GetAudioPath(record?.AudioFileName);
            if (record is null || path is null)
                throw new FileNotFoundException(Loc.Instance["History.RetryAudioMissing"]);

            var profile = record.ProfileId is { } profileId
                ? _profiles.Profiles.FirstOrDefault(candidate => candidate.Id == profileId)
                : _profiles.Profiles.FirstOrDefault(candidate => candidate.Name == record.ProfileName);
            var context = new RecordingContext(-1, record.Timestamp, record.AppProcessName,
                record.AppName, record.AppUrl, null, profile, "", null, false, null, null,
                LanguageSelection.Automatic, [], ct)
            {
                Capture = new LlmCallCapture(),
                PersistLlmCalls = _settings.Current.CaptureLlmProvenance,
                TranscriptionTaskUsed = record.TranscriptionTaskUsed,
            };
            if (IsPromptActionUnavailable(profile?.PromptActionId, ResolvePromptAction(context) is not null))
                throw new InvalidOperationException(Loc.Instance["History.RetryPromptActionUnavailable"]);

            var rawText = "";
            var finalText = "";
            var originalRecord = record;
            var failureStatus = TranscriptionRecordStatus.TranscriptionFailed;
            string? prompt = null;
            double? transcriptionSeconds = null;
            // From the retry's start, so the model load counts as it does in a dictation.
            var transcriptionStarted = Stopwatch.GetTimestamp();
            try
            {
                var wav = await File.ReadAllBytesAsync(path, ct);
                var languageHints = LanguageSelectionResolver.ResolveHints(profile, _settings.Current);
                var selection = LanguageSelectionResolver.ResolvePrimary(languageHints);
                var translate = ResolveTranscriptionTask(context) == "translate";
                var modelId = DictationLiveTarget.ResolveModelId(profile, _settings.Current);
                var rejection = _models.GetDisabledSpeechPlugin(modelId)?.Message
                    ?? (translate ? _models.GetTranslationRejection(modelId) : null);
                if (rejection is not null)
                    throw new InvalidOperationException(rejection);
                PluginTranscriptionResult result;
                bool supportsTranslation;
                bool severalLanguagesSent;
                string? sentLanguage;
                await using (var lease = await _models.AcquireTranscriptionAsync(modelId, cancellationToken: ct))
                {
                    var plugin = lease.Plugin;
                    record = record with { EngineUsed = plugin.ProviderId, ModelUsed = plugin.SelectedModelId };
                    supportsTranslation = plugin.SupportsTranslation;
                    (selection, languageHints) = plugin.ResolveEffectiveLanguage(selection, languageHints);
                    severalLanguagesSent = plugin.SendsSeveralLanguages(selection, languageHints);
                    sentLanguage = severalLanguagesSent || TranscriptionLanguageSelectionInvoker.KeepsTextLanguage(plugin)
                        ? null : selection.LanguageTag;
                    // The saved audio of a failed dictation is transcribed as the dictation it was.
                    using (TranscriptionRequestContext.Begin(TranscriptionPurpose.Dictation))
                    {
                        result = await plugin.TranscribeAsync(
                            wav,
                            selection,
                            languageHints,
                            translate,
                            TranscriptionPromptComposer.ForDictation(plugin, _dictionary.GetEnabledTerms()),
                            ct
                        );
                    }
                    transcriptionSeconds = Stopwatch.GetElapsedTime(transcriptionStarted).TotalSeconds;
                }
                // Formatting still trusts the first chosen language; only translation and History need a known one.
                var formattingLanguage = ResolvePostProcessingSourceLanguage(result.DetectedLanguage,
                    selection.LanguageTag, translate, supportsTranslation);
                result = WithoutBlankLanguage(result);
                context = context with
                {
                    SpokenLanguageUnknown = severalLanguagesSent && result.DetectedLanguage is null,
                };
                // Entries saved by older versions can name a guessed language here.
                record = record with
                {
                    Language = result.DetectedLanguage
                        ?? sentLanguage
                        ?? (context.SpokenLanguageUnknown ? null : record.Language),
                };
                var translationSourceLanguage = ResolvePostProcessingSourceLanguage(result.DetectedLanguage,
                    context.SpokenLanguageUnknown ? null : selection.LanguageTag, translate, supportsTranslation);
                rawText = SelectRawTextWithPreviewFallback(result.Text, "", out _);
                if (string.IsNullOrWhiteSpace(rawText))
                    throw new InvalidOperationException(Loc.Instance["History.RetryEmpty"]);

                failureStatus = TranscriptionRecordStatus.ProcessingFailed;
                var promptAction = ResolvePromptAction(context);
                prompt = promptAction?.SystemPrompt;
                var duration = LinuxDictationShortSpeechPolicy.ComputeDurationSeconds(wav);
                // If the action became unavailable during transcription, the catch records ProcessingFailed
                // with the localized message and new raw text, preserving the previous final text.
                if (IsPromptActionUnavailable(profile?.PromptActionId, ResolvePromptAction(context) is not null))
                    throw new InvalidOperationException(Loc.Instance["History.RetryPromptActionUnavailable"]);
                // Recovery has no audio timing snapshot, so it keeps the text vocabulary booster.
                var processed = await _pipeline.ProcessAsync(rawText,
                    BuildPipelineOptions(context, duration, formattingLanguage, translationSourceLanguage, selection.LanguageTag,
                        languageHints, translate, supportsTranslation, false, false, record.EngineUsed, record.ModelUsed), ct);
                finalText = ApplyProfileStyleFormatting(context, ReadVoiceCommands(processed).Text);
                if (string.IsNullOrWhiteSpace(finalText))
                    throw new InvalidOperationException(Loc.Instance["History.RetryEmpty"]);

                ct.ThrowIfCancellationRequested();
                var insertion = await _textInsertion.InsertTextAsync(new TextInsertionRequest(finalText, AutoPaste: false));
                if (insertion != InsertionResult.CopiedToClipboard)
                    throw new InvalidOperationException(Loc.Instance["History.RetryClipboardFailed"]);

                record = record with
                {
                    Status = TranscriptionRecordStatus.Succeeded,
                    FailureMessage = null,
                    RawText = rawText,
                    FinalText = finalText,
                    DurationSeconds = duration,
                    Language = record.Language ?? ChosenSpokenLanguage(context),
                    InsertionStatus = TextInsertionStatus.CopiedToClipboard,
                    InsertionFailureReason = null,
                    CleanupLevelUsed = ResolveCleanupLevel(context, promptAction),
                    CleanupApplied = WasPipelineStepChanged(processed, PostProcessingStepNames.Cleanup),
                    SnippetApplied = WasPipelineStepChanged(processed, PostProcessingStepNames.Snippets),
                    DictionaryCorrectionApplied = WasPipelineStepChanged(processed, PostProcessingStepNames.Dictionary),
                    PromptActionApplied = WasPipelineStepSucceeded(processed, PostProcessingStepNames.Llm),
                    TranslationApplied = WasPipelineStepChanged(processed, PostProcessingStepNames.Translation),
                    PendingCorrectionSuggestions = [],
                };
                record = WithRetryTimings(record, context, transcriptionSeconds);
            }
            catch (PluginRequestException) when (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var message = SanitizeForDisplay(ex.Message, rawText, finalText, prompt);
                var hasNewRawText = !string.IsNullOrWhiteSpace(rawText);
                if (!hasNewRawText)
                    record = originalRecord;
                var keepsFinalText = string.IsNullOrWhiteSpace(finalText) && !string.IsNullOrWhiteSpace(record.FinalText);
                var status = hasNewRawText ? failureStatus : record.Status;
                record = record with
                {
                    Status = status,
                    // A record that still reads as Succeeded keeps its own message: HasFailure
                    // gates the display, so writing one here would only hide it.
                    FailureMessage = status == TranscriptionRecordStatus.Succeeded
                        ? record.FailureMessage : message,
                    RawText = hasNewRawText ? rawText : record.RawText,
                    FinalText = !string.IsNullOrWhiteSpace(finalText) ? finalText
                        : !string.IsNullOrWhiteSpace(record.FinalText) ? record.FinalText
                        : hasNewRawText ? rawText : record.FinalText,
                };
                if (hasNewRawText)
                    record = WithRetryTimings(record, context, transcriptionSeconds, keepsFinalText);
                if (!_history.TryReplaceRecord(record))
                    throw new InvalidOperationException(Loc.Instance["History.RetryRecordMissing"]);
                throw new InvalidOperationException(message);
            }

            if (!_history.TryReplaceRecord(record))
                throw new InvalidOperationException(Loc.Instance["History.RetryRecordMissing"]);
            if (ReportedFailureNotice(context, rawText, finalText) is { } failureNotice)
                showNotice?.Invoke(failureNotice);
            return record;
        }
        finally
        {
            lock (_recoveryLock)
            {
                _cancellation.SetRetryRunning(false);
                _recoveryCts = null;
                _recoveryCompletion = null;
                recoveryCts.Dispose();
                _inFlightTracker.EndRecovery();
                completion.TrySetResult();
            }
        }
    }
}
