using Avalonia.Threading;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services.Hotkey.Evdev;
using TypeWhisper.Linux.Views;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Linux.Services;

public sealed class TransformSelectionService
{
    private readonly IActiveWindowService _activeWindow;
    private readonly AudioRecordingService _audio;
    private readonly SystemCommandAvailabilityService _commands;
    private readonly DictationCancellationTracker _cancellation;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ModelManagerService _models;
    private readonly OverlayCoordinator _overlayCoordinator;
    private readonly PromptProcessingService _promptProcessing;
    private readonly Lock _recordingLock = new();
    private readonly ISessionActivityMonitor _sessionActivity;
    private readonly ISettingsService _settings;

    private readonly TextInsertionService _textInsertion;
    private readonly Func<string, Task> _showWarningDialog;

    // Completes once the microphone of the last cancelled recording is closed. Guarded by _recordingLock.
    private Task _microphoneClosed = Task.CompletedTask;

    private volatile TransformRun? _processing;

    // The live recording. Whoever takes it out under _recordingLock stops it.
    private TransformRun? _recording;

    public TransformSelectionService(
        TextInsertionService textInsertion,
        AudioRecordingService audio,
        ModelManagerService models,
        PromptProcessingService promptProcessing,
        ISettingsService settings,
        IActiveWindowService activeWindow,
        SystemCommandAvailabilityService commands,
        OverlayCoordinator overlayCoordinator,
        DictationOrchestrator dictation,
        ISessionActivityMonitor sessionActivity,
        Func<string, Task>? showWarningDialog = null
    )
    {
        _textInsertion = textInsertion;
        _audio = audio;
        _models = models;
        _promptProcessing = promptProcessing;
        _settings = settings;
        _activeWindow = activeWindow;
        _commands = commands;
        _overlayCoordinator = overlayCoordinator;
        _cancellation = dictation.Cancellation;
        _sessionActivity = sessionActivity;
        _showWarningDialog = showWarningDialog ?? ShowWarningDialogAsync;
    }

    /// <summary>
    ///     How long recognition and the AI may each go without an answer; settable for tests. Only a
    ///     backstop: the services' own limits are shorter and say what went wrong.
    /// </summary>
    internal TimeSpan RequestDeadline { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>True while a transform records, runs or delivers its result: the clipboard is in use.</summary>
    public bool IsActive => _gate.CurrentCount == 0 || Volatile.Read(ref _recording) is not null;

    public async Task ToggleAsync()
    {
        if (!await _gate.WaitAsync(0))
        {
            ReportStillRunning();
            return;
        }

        TransformRun? run = null;
        try
        {
            Task microphoneClosed;
            lock (_recordingLock)
            {
                run = _recording;
                _recording = null;
                microphoneClosed = _microphoneClosed;
            }

            if (run is null)
            {
                await microphoneClosed;
                run = new TransformRun(
                    _cancellation.BeginJob(isRecording: true, StopCanceledRecordingAsync),
                    _overlayCoordinator.Acquire(OverlayRequester.Transform)
                );
                await StartAsync(run);
            }
            else
            {
                _processing = run;
                await StopAndTransformAsync(run);
            }
        }
        catch (Exception ex) when (run?.Token.IsCancellationRequested == true)
        {
            Trace.WriteLine($"[TransformSelection] Canceled: {ex.GetType().Name}");
            ReportCanceled(run);
        }
        finally
        {
            _processing = null;
            if (run is not null && !ReferenceEquals(Volatile.Read(ref _recording), run))
            {
                _cancellation.End(run.Job);
            }

            _gate.Release();
        }
    }

    /// <summary>
    ///     Closes the microphone of a cancelled recording. Before the recording runs and after it has
    ///     stopped, the task that holds the gate sees the cancelled token itself.
    /// </summary>
    private Task StopCanceledRecordingAsync()
    {
        TransformRun run;
        Task closed;
        lock (_recordingLock)
        {
            if (_recording is not { Token.IsCancellationRequested: true, CaptureSession: { } capture } recording)
            {
                return Task.CompletedTask;
            }

            run = recording;
            _recording = null;
            closed = _microphoneClosed = Task.Run(() =>
            {
                try
                {
                    _audio.StopRecording(capture, buildWav: false);
                    _audio.ReleaseCapturedAudio(capture);
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"[TransformSelection] Failed to stop the canceled recording: {ex}");
                }
            });
        }

        _cancellation.End(run.Job);
        ReportCanceled(run);
        return closed;
    }

    internal static string BuildTransformPrompt(string selectedText, string command)
    {
        return $"""
                You edit the user's selected text according to their command below.
                Actually apply the command — rewrite, shorten, lengthen, reformat, or restyle the text
                as asked. Do NOT return the text unchanged unless the command explicitly asks you to.
                Keep the original meaning and any essential facts unless the command says otherwise.
                Output ONLY the edited text — no preamble, no quotes, no explanation, no markdown fences.

                Command:
                {command}

                Selected text:
                {selectedText}
                """;
    }

    internal static bool IsCancelCommand(string command)
    {
        var normalized = command.Trim().Trim('.', '!', '?', ',');
        return normalized.Equals("cancel", StringComparison.OrdinalIgnoreCase)
               || normalized.Equals("cancel that", StringComparison.OrdinalIgnoreCase)
               || normalized.Equals("never mind", StringComparison.OrdinalIgnoreCase)
               || normalized.Equals("nevermind", StringComparison.OrdinalIgnoreCase)
               || normalized.Equals("stop", StringComparison.OrdinalIgnoreCase);
    }

    // Test seam: lets the terminal-aware copy-shortcut decision be tested without constructing the full service. See audit §3 M5.
    internal static async Task<TransformSelectionCapture> CaptureSelectionForTransformAsync(
        TextInsertionService textInsertion,
        IActiveWindowService activeWindow,
        CancellationToken cancelToken = default
    )
    {
        var targetSnapshot = await activeWindow.GetActiveWindowSnapshotAsync(
            CancellationToken.None
        );
        cancelToken.ThrowIfCancellationRequested();
        var selectedText = await textInsertion.CaptureSelectedTextAsync(
            TextInsertionService.IsTerminalApp(targetSnapshot?.ProcessName),
            cancelToken
        );
        return new TransformSelectionCapture(selectedText, targetSnapshot);
    }

    // Test seam: decides whether the captured window is still the target. See audit §3 M6.
    // Field or selection drift inside that window is caught by ResolveReplacementTargetAsync.
    internal static bool HasSelectionTargetChanged(
        [NotNullWhen(false)] ActiveWindowSnapshot? captured,
        [NotNullWhen(false)] ActiveWindowSnapshot? current
    )
    {
        // Missing identity now fails closed to clipboard. Process-name equality used to
        // authorize replacement here, but it cannot distinguish two windows of the same app.
        if (
            captured is null
            || current is null
            || string.IsNullOrWhiteSpace(captured.Source)
            || string.IsNullOrWhiteSpace(current.Source)
            || string.IsNullOrWhiteSpace(captured.WindowId)
            || string.IsNullOrWhiteSpace(current.WindowId)
        )
        {
            return true;
        }

        return !string.Equals(captured.Source, current.Source, StringComparison.Ordinal)
               || !string.Equals(
                   captured.WindowId,
                   current.WindowId,
                   StringComparison.Ordinal
               )
               || !string.Equals(
                   captured.AppId,
                   current.AppId,
                   StringComparison.OrdinalIgnoreCase
               );
    }

    // Test seam: re-checks that the captured window still holds focus and still has the captured
    // text selected. Returns the captured snapshot while replacement is still safe, null once the
    // target changed. The probe swallows per-provider cancellation and reports a null snapshot, so
    // an expired processing deadline is rethrown here into the timeout handling — otherwise it
    // reads as a focus change.
    internal static async Task<ActiveWindowSnapshot?> ResolveReplacementTargetAsync(
        TextInsertionService textInsertion,
        IActiveWindowService activeWindow,
        ActiveWindowSnapshot? capturedSnapshot,
        string capturedSelectedText,
        CancellationToken processingToken
    )
    {
        var currentSnapshot = await activeWindow.GetActiveWindowSnapshotAsync(processingToken);
        processingToken.ThrowIfCancellationRequested();
        if (HasSelectionTargetChanged(capturedSnapshot, currentSnapshot))
        {
            return null;
        }

        // The window identity can't tell two fields apart, so probe the selection again: another
        // field or a moved selection no longer copies the captured text.
        var currentSelectedText = await textInsertion.CaptureSelectedTextAsync(
            TextInsertionService.IsTerminalApp(capturedSnapshot.ProcessName),
            processingToken
        );
        processingToken.ThrowIfCancellationRequested();
        if (!string.Equals(currentSelectedText, capturedSelectedText, StringComparison.Ordinal))
        {
            return null;
        }

        // The copy probe waits on the clipboard, so focus can move while it runs.
        var afterProbeSnapshot = await activeWindow.GetActiveWindowSnapshotAsync(processingToken);
        processingToken.ThrowIfCancellationRequested();
        return HasSelectionTargetChanged(capturedSnapshot, afterProbeSnapshot)
            ? null
            : capturedSnapshot;
    }

    internal static Task<InsertionResult> DeliverValidatedTransformAsync(
        TextInsertionService textInsertion,
        string transformed,
        ActiveWindowSnapshot targetSnapshot,
        bool isWaylandSession,
        Action? onDelivering = null,
        CancellationToken cancelWaiting = default
    )
    {
        var targetWindowId = !isWaylandSession
                             && string.Equals(
                                 targetSnapshot.Source,
                                 "xdotool",
                                 StringComparison.Ordinal
                             )
            ? targetSnapshot.WindowId
            : null;
        return textInsertion.InsertTextAsync(new TextInsertionRequest(
            transformed,
            true,
            targetWindowId,
            targetSnapshot.ProcessName,
            targetSnapshot.Title,
            OnDelivering: onDelivering,
            CancelWaiting: cancelWaiting
        ));
    }

    // Test seam: delivers an aborted transform clipboard-only so it can never paste into the now-focused window. See audit §3 M6.
    internal static Task<InsertionResult> DeliverAbortedTransformAsync(
        TextInsertionService textInsertion,
        string transformed,
        Action? onDelivering = null,
        CancellationToken cancelWaiting = default
    ) => textInsertion.InsertTextAsync(new TextInsertionRequest(
        transformed, AutoPaste: false, OnDelivering: onDelivering, CancelWaiting: cancelWaiting));

    public event EventHandler<DictationOverlayState>? OverlayStateChanged;

    /// <summary>
    ///     Why the transform must be refused before the selection is captured and the microphone
    ///     opens, or null when it may proceed. A configured-but-unavailable provider is a
    ///     configuration fact known now, so failing after the recording would just waste it.
    ///     Exposed internally for unit testing.
    /// </summary>
    internal static string? DescribeProviderRefusal(PromptProcessingService promptProcessing)
    {
        return promptProcessing.HasNoProviderForRequest()
            ? Localization.Loc.Instance["Prompts.NoProviderConfigure"]
            : promptProcessing.TryDescribeSelectedProviderProblem();
    }

    private async Task StartAsync(TransformRun run)
    {
        // A lock after this check cancels the run.
        if (!_sessionActivity.IsInputAllowed)
        {
            Trace.WriteLine("[TransformSelection] Start rejected: session locked or inactive.");
            return;
        }

        var providerRefusal = DescribeProviderRefusal(_promptProcessing);
        if (providerRefusal is not null)
        {
            await ShowWarningAsync(run, providerRefusal);
            return;
        }

        var (selectedText, targetSnapshot) = await CaptureSelectionForTransformAsync(
            _textInsertion, _activeWindow, run.Token);
        run.Token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(selectedText))
        {
            await ShowWarningAsync(run, "Select text before using Transform Selection.");
            return;
        }

        AudioRecordingService.AudioCaptureSession? captureSession;
        try
        {
            captureSession = _audio.TryStartRecording(_settings.Current.WhisperModeEnabled);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[TransformSelection] Failed to start recording: {ex}");
            await ShowWarningAsync(run, $"Could not start recording: {ex.Message}");
            return;
        }

        if (captureSession is null)
        {
            await ShowWarningAsync(run, "Could not start recording. Check your microphone settings.");
            return;
        }

        run.SelectedText = selectedText;
        run.TargetSnapshot = targetSnapshot;
        run.CaptureSession = captureSession;
        run.Job.IsMicrophoneOpen = true;
        PublishOverlay(run, state =>
            state with
            {
                IsOverlayVisible = true,
                ShowFeedback = false,
                FeedbackText = null,
                FeedbackIsError = false,
                IsRecording = true,
                StatusText = Localization.Loc.Instance["Overlay.TransformPrompt"],
                PartialText = selectedText,
                ActiveAppName = ResolveActiveAppName(targetSnapshot),
                SessionStartedAtUtc = DateTime.UtcNow,
            }
        );
        Volatile.Write(ref _recording, run);
        if (run.Token.IsCancellationRequested)
        {
            await StopCanceledRecordingAsync();
        }
    }

    private async Task StopAndTransformAsync(TransformRun run)
    {
        PublishOverlay(run, state =>
            state with
            {
                IsOverlayVisible = true,
                ShowFeedback = false,
                FeedbackText = null,
                IsRecording = false,
                StatusText = Localization.Loc.Instance["Overlay.TransformProcessing"],
                PartialText = run.SelectedText,
                ActiveAppName = ResolveActiveAppName(run.TargetSnapshot),
                SessionStartedAtUtc = null,
            }
        );

        byte[] wav;
        try
        {
            wav = await _audio.StopRecordingAsync(run.CaptureSession!, cancellationToken: run.Token);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[TransformSelection] Failed to stop recording: {ex}");
            await ShowWarningAsync(run, $"Could not stop recording: {ex.Message}");
            return;
        }
        finally
        {
            _cancellation.EndRecording(run.Job);
        }

        run.Token.ThrowIfCancellationRequested();

        if (wav.Length == 0)
        {
            await ShowWarningAsync(run, "No command audio was recorded.");
            return;
        }

        using var processingCts = CancellationTokenSource.CreateLinkedTokenSource(run.Token);
        processingCts.CancelAfter(RequestDeadline);
        try
        {
            ModelManagerService.TranscriptionLease lease;
            try
            {
                lease = await DictationOrchestrator.WaitUnlessCanceledAsync(
                    ct => _models.AcquireTranscriptionAsync(cancellationToken: ct),
                    processingCts.Token,
                    static late => late.DisposeAsync()
                );
            }
            catch (InvalidOperationException)
            {
                await ShowWarningAsync(run, "No transcription model is configured.");
                return;
            }

            await using var leaseScope = new DictationOrchestrator.TranscriptionLeaseScope(lease);
            var plugin = lease.Plugin;

            PublishStatus(run, "Transcribing transform command...");
            var resolvedHints = _settings.Current.GetLanguageHints();
            var (languageSelection, languageHints) = plugin.ResolveEffectiveLanguage(
                LanguageSelectionResolver.ResolvePrimary(resolvedHints),
                resolvedHints
            );
            string? command;
            try
            {
                using (TranscriptionRequestContext.Begin(TranscriptionPurpose.Dictation))
                {
                    var transcription = await DictationOrchestrator.WaitUnlessCanceledAsync(
                        ct =>
                        {
                            // Off this thread, because an engine can also block before its first await.
                            var running = Task.Run(() => plugin.TranscribeAsync(
                                wav,
                                languageSelection,
                                languageHints,
                                false,
                                null,
                                ct
                            ), CancellationToken.None);
                            leaseScope.Transcription = running;
                            return running;
                        },
                        processingCts.Token
                    );
                    // ReSharper disable once ConditionalAccessQualifierIsNonNullableAccordingToAPIContract -- Text comes from a plugin TranscribeAsync result; the non-null annotation is not guaranteed across plugin implementations
                    command = transcription.Text?.Trim();
                }
            }
            finally
            {
                // Native transcription is done — release _modelLock before the
                // LLM transform and text insertion below so a concurrent
                // dictation isn't blocked by them. The scope-end dispose is a
                // harmless idempotent no-op.
                // ReSharper disable once DisposeOnUsingVariable -- intentional early dispose to release the model lock before the LLM transform; the scope-end dispose is idempotent
                await leaseScope.DisposeAsync();
            }

            // A non-speech marker like "[BLANK_AUDIO]" is not an edit instruction; sending it to the
            // LLM would rewrite the selection anyway.
            if (string.IsNullOrWhiteSpace(command) || WhisperHallucinationFilter.IsNonSpeechAnnotation(command))
            {
                await ShowWarningAsync(run, "The transform command returned no text.");
                return;
            }

            if (IsCancelCommand(command))
            {
                Commit(run);
                ReportCanceled(run);
                return;
            }

            PublishStatus(run, $"Applying: {command}");
            var prompt = BuildTransformPrompt(run.SelectedText, command);
            processingCts.CancelAfter(RequestDeadline);
            var transformed = await DictationOrchestrator.WaitUnlessCanceledAsync(
                ct => Task.Run(() => _promptProcessing.ProcessSystemPromptAsync(
                    prompt,
                    run.SelectedText,
                    ct: ct
                ), CancellationToken.None),
                processingCts.Token
            );
            if (string.IsNullOrWhiteSpace(transformed))
            {
                await ShowWarningAsync(run, "The transform result was empty.");
                return;
            }

            var replacementTarget = await ResolveReplacementTargetAsync(
                _textInsertion,
                _activeWindow,
                run.TargetSnapshot,
                run.SelectedText,
                processingCts.Token
            );
            if (replacementTarget is null)
            {
                await AbortReplacementAsync(run, transformed);
                return;
            }

            PublishStatus(run, "Replacing selected text...");
            var insertion = await DeliverValidatedTransformAsync(
                _textInsertion,
                transformed,
                replacementTarget,
                _commands.IsWaylandSession,
                () => Commit(run),
                run.Token
            );

            switch (insertion)
            {
                case InsertionResult.CopiedToClipboard:
                    await ShowWarningAsync(
                        run,
                        "Transformed text copied. Paste manually to replace the selection."
                    );
                    break;
                case InsertionResult.MissingClipboardTool:
                    await ShowWarningAsync(run, ClipboardToolMissingMessage());
                    break;
                case InsertionResult.MissingPasteTool:
                    await ShowWarningAsync(run, _commands.GetSnapshot().PasteToolInstallHint);
                    break;
                case not InsertionResult.Pasted and not InsertionResult.Typed:
                    await ShowWarningAsync(run, "Could not insert transformed text.");
                    break;
                default:
                    ShowFeedback(run, "Selection transformed.", false);
                    break;
            }
        }
        catch (Exception ex) when (!run.Token.IsCancellationRequested)
        {
            var deadlineExpired = processingCts.IsCancellationRequested;
            if (!deadlineExpired)
            {
                Trace.WriteLine($"[TransformSelection] Transform failed: {ex}");
            }

            await ShowWarningAsync(run, ProcessingFailureMessage(ex, deadlineExpired));
        }
    }

    internal static string ProcessingFailureMessage(Exception exception, bool deadlineExpired)
    {
        return deadlineExpired
            ? "Transform selection timed out."
            : $"Transform selection failed: {LanguageSelectionUiMessage.From(exception)}";
    }

    private async Task AbortReplacementAsync(TransformRun run, string transformed)
    {
        var insertion = await DeliverAbortedTransformAsync(
            _textInsertion, transformed, () => Commit(run), run.Token);
        var message = insertion switch
        {
            InsertionResult.CopiedToClipboard =>
                "Focus or the selection changed while transforming — the original selection was left alone. "
                + "Transformed text copied; paste manually to replace it.",
            InsertionResult.MissingClipboardTool => ClipboardToolMissingMessage(),
            _ =>
                "Focus or the selection changed while transforming, and the transformed text could not be copied. "
                + "The original selection was left alone.",
        };
        await ShowWarningAsync(run, message);
    }

    /// <summary>From here on Escape does nothing: stopping halfway could leave part of the text.</summary>
    private void Commit(TransformRun run)
    {
        if (!_cancellation.TryCommit(run.Job))
        {
            throw new OperationCanceledException(run.Token);
        }
    }

    private void ReportCanceled(TransformRun run) =>
        ShowFeedback(run, Localization.Loc.Instance["Overlay.Canceled"], false);

    private void ReportStillRunning()
    {
        if (_processing is { } run)
        {
            // Its result may be on screen already, while a message waits to be closed.
            PublishOverlay(run, state => state.ShowFeedback
                ? state
                : state with { StatusText = Localization.Loc.Instance["Overlay.TransformStillRunning"] });
        }
    }

    private async Task ShowWarningAsync(TransformRun run, string message)
    {
        // The run is over, so Escape must not stay taken while the message is open.
        Commit(run);
        _cancellation.End(run.Job);
        ShowFeedback(run, message, true);
        await _showWarningDialog(message);
    }

    private static async Task ShowWarningDialogAsync(string message)
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            // Another app has the focus; see PromptPaletteService.ShowWarningAsync.
            var dialog = new MessageDialogWindow { Topmost = true };
            await dialog.ShowMessageAsync("TypeWhisper", message);
        });
    }

    private void PublishStatus(TransformRun run, string message)
    {
        PublishOverlay(run, state =>
            state with
            {
                IsOverlayVisible = true,
                StatusText = message,
                ShowFeedback = false,
                FeedbackText = null,
                IsRecording = false,
                SessionStartedAtUtc = null,
            }
        );
    }

    private void ShowFeedback(TransformRun run, string message, bool isError)
    {
        PublishOverlay(run, _ => new DictationOverlayState
        {
            IsOverlayVisible = false,
            ShowFeedback = true,
            FeedbackIsError = isError,
            FeedbackText = message,
            StatusText = message,
        });
    }

    private static string? ResolveActiveAppName(ActiveWindowSnapshot? snapshot)
    {
        return string.IsNullOrWhiteSpace(snapshot?.ProcessName)
            ? snapshot?.Title
            : snapshot.ProcessName;
    }

    private static string ClipboardToolMissingMessage()
    {
        return WaylandSessionDetector.HasWaylandDisplay()
            ? "Install wl-clipboard to copy transformed text."
            : "Install xclip to copy transformed text.";
    }

    private void PublishOverlay(TransformRun run, Func<DictationOverlayState, DictationOverlayState> updater)
    {
        // A second press of the shortcut can publish while the run does.
        lock (run.OverlayLock)
        {
            var state = updater(run.OverlayState);
            // Refused once a newer run has the overlay.
            if (!_overlayCoordinator.Update(run.OverlayToken, _ => state))
            {
                return;
            }

            run.OverlayState = state;
            OverlayStateChanged?.Invoke(this, state);
        }
    }

    internal sealed record TransformSelectionCapture(
        string SelectedText,
        ActiveWindowSnapshot? TargetSnapshot
    );

    /// <summary>One transform, from the first press of the shortcut until its text is delivered.</summary>
    private sealed class TransformRun(CancellableJob job, OverlayPresentationToken overlayToken)
    {
        internal CancellableJob Job { get; } = job;
        internal CancellationToken Token => Job.Token;
        internal Lock OverlayLock { get; } = new();
        internal DictationOverlayState OverlayState { get; set; } = DictationOverlayState.Hidden;
        internal OverlayPresentationToken OverlayToken { get; } = overlayToken;

        // Set once the microphone is open.
        internal AudioRecordingService.AudioCaptureSession? CaptureSession { get; set; }
        internal string SelectedText { get; set; } = "";
        internal ActiveWindowSnapshot? TargetSnapshot { get; set; }
    }
}
