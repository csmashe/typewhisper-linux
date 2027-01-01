using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using System.Diagnostics;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Linux.Views;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Linux.Services;

public sealed class PromptPaletteService
{
    private readonly ActiveWindowService _activeWindow;
    private readonly ActionPluginExecutionHost _actionPluginExecutionHost;
    private readonly DictationOrchestrator _dictation;
    private readonly PaletteTargetFocus _focus;
    private readonly OverlayCoordinator _overlayCoordinator;
    private readonly PluginManager _pluginManager;
    private readonly PromptProcessingService _processing;
    private readonly IPromptActionService _promptActions;
    private readonly RecentTranscriptionStore _recentTranscriptions;
    private readonly IServiceProvider _services;
    private readonly TextInsertionService _textInsertion;

    internal static string NoProviderMessage =>
        Loc.Instance["Prompts.NoProviderConfigure"];

    /// <summary>
    ///     How long a request may go without new text; settable for tests. Only a backstop: the
    ///     providers' own limits are shorter and say what went wrong.
    /// </summary>
    internal TimeSpan RequestDeadline { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Shows a message and returns once it is closed; settable for tests.</summary>
    internal Func<string, Task> Warn { get; set; } = message => ShowWarningAsync("TypeWhisper", message);

    private bool _opening;
    private int _activeRuns;
    private int _directRunning;

    public PromptPaletteService(
        IServiceProvider services,
        IPromptActionService promptActions,
        PromptProcessingService processing,
        TextInsertionService textInsertion,
        RecentTranscriptionStore recentTranscriptions,
        PluginManager pluginManager,
        ActiveWindowService activeWindow,
        ActionPluginExecutionHost actionPluginExecutionHost,
        DictationOrchestrator dictation,
        OverlayCoordinator overlayCoordinator
    )
    {
        _services = services;
        _promptActions = promptActions;
        _processing = processing;
        _textInsertion = textInsertion;
        _recentTranscriptions = recentTranscriptions;
        _pluginManager = pluginManager;
        _activeWindow = activeWindow;
        _actionPluginExecutionHost = actionPluginExecutionHost;
        _dictation = dictation;
        _overlayCoordinator = overlayCoordinator;
        _focus = new PaletteTargetFocus(activeWindow);
    }

    /// <summary>True from selection capture until the result is delivered: the clipboard is in use.</summary>
    public bool IsActive => Volatile.Read(ref _activeRuns) > 0;

    public async Task TogglePaletteAsync()
    {
        if (_opening)
        {
            return;
        }

        _opening = true;
        Interlocked.Increment(ref _activeRuns);
        try
        {
            await OpenPaletteAsync();
        }
        finally
        {
            Interlocked.Decrement(ref _activeRuns);
            _opening = false;
        }
    }

    /// <summary>
    ///     Direct-hotkey entry point: runs the action by ID on the current selection
    ///     without opening the palette. Manual-only actions are not filtered here
    ///     (that's the B13 flag's purpose). Disabled actions are filtered by
    ///     <see cref="IPromptActionService.EnabledActions" /> so stale hotkeys are no-ops.
    ///     <paramref name="memorySourceId" /> is the triggering profile's
    ///     <see cref="Profile.MemorySourceId" />; null follows the global memory setting.
    /// </summary>
    public async Task ExecuteActionDirectAsync(string actionId, string? memorySourceId = null)
    {
        var action = _promptActions.EnabledActions.FirstOrDefault(a => a.Id == actionId);
        if (action is null)
        {
            return;
        }

        // Before anything else, so that a second press can't send a second request.
        if (Interlocked.Exchange(ref _directRunning, 1) == 1)
        {
            _dictation.TryPublishTransientFeedback(Loc.Instance["PromptPalette.StillRunning"], isError: false);
            return;
        }

        using var run = new BackgroundRun(
            this, action, OverlayRequester.PromptAction, () => Volatile.Write(ref _directRunning, 0));
        var targetWindowId = _activeWindow.GetActiveWindowId();
        // xdotool can't see native Wayland windows, so only the compositor snapshot can tell
        // that focus moved to another window during the LLM call.
        var targetWindow = await CaptureWindowSnapshotAsync(_activeWindow.GetActiveWindowSnapshotAsync);

        Interlocked.Increment(ref _activeRuns);
        try
        {
            if (run.Token.IsCancellationRequested)
            {
                ReportCanceled(run);
                return;
            }

            var captured = await _textInsertion.CaptureSelectedTextAsync(cancellation: run.Token);
            if (run.Token.IsCancellationRequested)
            {
                ReportCanceled(run);
                return;
            }

            if (string.IsNullOrWhiteSpace(captured))
            {
                return;
            }

            run.ShowProgress();

            // No palette window: streaming has no UI sink (null → no-op renders),
            // but the result still streams + falls back to batch before configured delivery.
            await ExecuteActionAsync(action, captured, null, run, targetWindowId, targetWindow, memorySourceId);
        }
        finally
        {
            Interlocked.Decrement(ref _activeRuns);
        }
    }

    private async Task OpenPaletteAsync()
    {
        var actions = _promptActions.EnabledActions;
        if (actions.Count == 0)
        {
            return;
        }

        // Capture the target window before the palette steals focus, so the paste
        // can re-activate it and land in the editor even while the palette streamed.
        var targetWindowId = _activeWindow.GetActiveWindowId();
        var targetWindow = await CaptureWindowSnapshotAsync(_activeWindow.GetActiveWindowSnapshotAsync);
        if (WaylandSessionDetector.IsWaylandSession() && targetWindow is { Source: "xdotool" })
        {
            // xdotool can't see native Wayland windows, so its answer may be some other app.
            targetWindow = null;
        }

        var capturedText = await _textInsertion.CaptureSelectedTextAsync();

        PromptAction? selectedAction = null;
        PromptPaletteWindow? window = null;
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            window = _services.GetRequiredService<PromptPaletteWindow>();
            window.SourceText = capturedText;
            window.SetActions(actions);
            selectedAction = await window.ShowAndWaitAsync();
        });

        // Null pick = window already closed itself. A real pick leaves it open
        // in running state so the result can stream in; ExecuteActionAsync owns closing it.
        if (selectedAction is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(capturedText))
        {
            await CloseWindowAsync(window);
            return;
        }

        await ExecuteActionAsync(selectedAction, capturedText, window, null, targetWindowId, targetWindow, null);
    }

    private async Task ExecuteActionAsync(
        PromptAction action,
        string capturedText,
        PromptPaletteWindow? window,
        BackgroundRun? run,
        string? targetWindowId,
        ActiveWindowSnapshot? targetWindow,
        string? memorySourceId
    )
    {
        if (_processing.HasNoProviderForRequest(action.ProviderOverride))
        {
            await CloseWindowAsync(window);
            await WarnAfterAsync(run, NoProviderMessage);
            return;
        }

        // userToken is tripped only by a genuine user abort (Escape/palette close).
        // Kept separate from the request deadline so an abort ends silently, while a
        // timeout is reported.
        using var windowCts = new CancellationTokenSource();
        var userToken = run?.Token ?? windowCts.Token;
        if (window is not null)
        {
            // ReSharper disable once AccessToDisposedClosure -- awaited.
            await Dispatcher.UIThread.InvokeAsync(() => window.AttachRunCancellation(windowCts));
        }

        string result;
        var focusReturned = false;
        try
        {
            result = await RunActionAsync(action, capturedText, window, memorySourceId, userToken);

            // Only while the palette still has the focus: a user who moved on keeps the app they went to.
            if (window is not null && await Dispatcher.UIThread.InvokeAsync(() => window.IsActive))
            {
                await _focus.ActivateAsync(targetWindow);
                focusReturned = true;
            }

            // Don't paste a result the user aborted while it was being finalized.
            userToken.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (
            ClassifyCancellationOrigin(ex, userToken, CancellationToken.None)
            == PromptPaletteCancellationOrigin.UserCancellation
        )
        {
            // Genuine user abort — best effort, no insertion.
            await CloseWindowAsync(window);
            ReportCanceled(run);
            return;
        }
        catch (Exception ex)
        {
            await CloseWindowAsync(window);
            Debug.WriteLine($"[PromptPalette] Prompt processing failed: {ex}");
            await WarnAfterAsync(run, $"Prompt processing failed: {ex.Message}");
            return;
        }

        // Delivery phase. Closing the palette trips windowCts (PromptPaletteWindow.OnClosed
        // cancels it unconditionally), so nothing below may consult it — a delivery
        // failure is never a user abort.
        try
        {
            // Close the palette BEFORE inserting so focus returns to the target
            // app and the paste lands where the user selected the text.
            await CloseWindowAsync(window);

            var actionPlugin = ResolveActionPlugin(action);
            await RouteActionDeliveryAsync(
                action.TargetActionPluginId,
                actionPlugin,
                () => InsertResultAsync(result, run, targetWindowId, targetWindow, focusReturned),
                resolvedActionPlugin => DeliverToActionPluginAsync(resolvedActionPlugin, action, result, capturedText, run),
                async targetActionPluginId =>
                {
                    Debug.WriteLine(
                        $"[PromptPalette] Configured action plugin '{targetActionPluginId}' is unavailable."
                    );
                    await ReportLostResultAsync(
                        run,
                        result,
                        Loc.Instance.GetString(
                            "PromptPalette.ActionPluginUnavailable",
                            targetActionPluginId
                        )
                    );
                }
            );
        }
        catch (OperationCanceledException) when (run?.Token.IsCancellationRequested == true)
        {
            ReportCanceled(run);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[PromptPalette] Prompt processing failed: {ex}");
            await WarnAfterAsync(run, $"Prompt processing failed: {ex.Message}");
        }
    }

    /// <summary>
    ///     The palette window is closed by now, so Escape reaches the plugin the same way for every
    ///     prompt action. An answer the plugin didn't take stays available.
    /// </summary>
    private async Task DeliverToActionPluginAsync(
        IActionPlugin actionPlugin, PromptAction action, string result, string capturedText, BackgroundRun? directRun)
    {
        using var ownRun = directRun is null ? new BackgroundRun(this, action, OverlayRequester.PalettePromptAction) : null;
        var run = directRun ?? ownRun!;
        run.Commit();
        run.ShowProgress();
        ActionPluginExecutionResult outcome;
        try
        {
            outcome = await ExecuteActionPluginAsync(
                _actionPluginExecutionHost,
                actionPlugin,
                result,
                capturedText,
                PublishActionResult,
                new CancellableAction(_dictation.Cancellation, run.Job)
            );
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[PromptPalette] Action plugin failed: {ex}");
            await ReportLostResultAsync(run, result, $"Prompt processing failed: {ex.Message}");
            return;
        }

        if (outcome.IsCanceled)
        {
            KeepResult(result);
        }
        else if (!outcome.Success)
        {
            await ReportLostResultAsync(run, result, outcome.Message);
        }
    }

    // A failure gets a message window instead, which also says how to get the answer.
    private bool PublishActionResult(ActionPluginExecutionResult outcome) =>
        (outcome.Success || outcome.IsCanceled) && _dictation.TryPublishActionFeedback(outcome);

    private void ReportCanceled(BackgroundRun? run)
    {
        if (run is null)
        {
            return;
        }

        run.Dispose();
        _dictation.TryPublishTransientFeedback(Loc.Instance["Overlay.Canceled"], isError: false);
    }

    /// <summary>Ends the run first, so that Escape and the shortcut are free while the message is open.</summary>
    private Task WarnAfterAsync(BackgroundRun? run, string message)
    {
        run?.Dispose();
        return Warn(message);
    }

    private async Task InsertResultAsync(
        string result,
        BackgroundRun? run,
        string? targetWindowId,
        ActiveWindowSnapshot? targetWindow,
        bool focusReturned
    )
    {
        var isWayland = WaylandSessionDetector.IsWaylandSession();
        var hasTargetWindow = !string.IsNullOrWhiteSpace(targetWindow?.WindowId);
        if (isWayland && hasTargetWindow)
        {
            // The compositor's window decides here; xdotool's may be a stale XWayland one.
            targetWindowId = null;
        }

        bool focused;
        if (!hasTargetWindow && (isWayland || string.IsNullOrEmpty(targetWindowId)) && _activeWindow.CanActivateWindows())
        {
            // KWin could not name the original window, so the focused one may be any app.
            focused = false;
        }
        else if (focusReturned && hasTargetWindow && string.IsNullOrEmpty(targetWindowId))
        {
            // Nothing re-activates the window later, so a closing palette's focus change has to settle first.
            focused = await _focus.WaitForRestorationAsync(targetWindow!);
        }
        else
        {
            focused = await IsTargetWindowStillFocusedAsync(
                _activeWindow.GetActiveWindowSnapshotAsync,
                targetWindow,
                targetWindowId,
                isWayland
            );
        }

        var cancelWaiting = run?.Token ?? CancellationToken.None;
        var left = !focused;
        InsertionResult insertion;
        if (focused)
        {
            var check = _focus.StillFocusedCheck(isWayland ? null : targetWindowId, hasTargetWindow ? targetWindow : null);
            insertion = await _textInsertion.InsertTextAsync(
                new TextInsertionRequest(
                    result,
                    TargetWindowId: targetWindowId,
                    TargetStillFocused: check is null ? null : async () => !(left = !await check()),
                    OnDelivering: () => run?.Commit(),
                    CancelWaiting: cancelWaiting
                )
            );
        }
        else
        {
            insertion = await _textInsertion.InsertTextAsync(new TextInsertionRequest(
                result, AutoPaste: false, OnDelivering: () => run?.Commit(), CancelWaiting: cancelWaiting));
        }

        if (left)
        {
            Trace.WriteLine("[PromptPalette] Auto paste fell back to clipboard: focus moved off the prompt's window.");
        }

        if (insertion is InsertionResult.Failed or InsertionResult.MissingClipboardTool or InsertionResult.MissingPasteTool)
        {
            await ReportLostResultAsync(
                run,
                result,
                Loc.Instance[left ? "PromptPalette.FocusChangedNotCopied" : "RecentTranscriptions.InsertionFailed"]
            );
        }
        else if (left && insertion is InsertionResult.CopiedToClipboard)
        {
            await WarnAfterAsync(run, Loc.Instance["PromptPalette.FocusChangedCopied"]);
        }
    }

    // Kept in memory like a dictation, so "Copy last transcription" still finds the answer.
    private void KeepResult(string result) =>
        _recentTranscriptions.RecordTranscription(Guid.NewGuid().ToString(), result, DateTime.UtcNow, null, null);

    private Task ReportLostResultAsync(BackgroundRun? run, string result, string message)
    {
        KeepResult(result);
        return WarnAfterAsync(run, $"{message}\n\n{Loc.Instance["PromptPalette.ResultKept"]}");
    }

    private static async Task<ActiveWindowSnapshot?> CaptureWindowSnapshotAsync(
        Func<CancellationToken, Task<ActiveWindowSnapshot?>> snapshotProvider
    )
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            return await snapshotProvider(cts.Token);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[PromptPalette] Target window snapshot failed: {ex.GetType().Name}");
            return null;
        }
    }

    // Extracted for tests. Without a captured window id there's nothing to compare, so paste as before.
    internal static async Task<bool> IsTargetWindowStillFocusedAsync(
        Func<CancellationToken, Task<ActiveWindowSnapshot?>> snapshotProvider,
        ActiveWindowSnapshot? captured,
        string? targetWindowId,
        bool isWaylandSession
    )
    {
        // On X11 TextInsertionService re-activates the xdotool window before pasting.
        if (!isWaylandSession && !string.IsNullOrEmpty(targetWindowId))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(captured?.WindowId))
        {
            return true;
        }

        var current = await CaptureWindowSnapshotAsync(snapshotProvider);
        return !DictationOrchestrator.HasTargetWindowChanged(captured, current);
    }

    /// <summary>
    ///     Extracted for tests: a configured-but-unresolved action target must surface a routing
    ///     error instead of silently falling back to ordinary insertion (audit §2 M2 / PA7).
    /// </summary>
    internal static async Task RouteActionDeliveryAsync(
        string? targetActionPluginId,
        IActionPlugin? actionPlugin,
        Func<Task> insertText,
        Func<IActionPlugin, Task> executeActionPlugin,
        Func<string, Task> reportRoutingError
    )
    {
        var actionPluginUnavailable = DictationOrchestrator.IsActionPluginTargetUnavailable(
            targetActionPluginId,
            actionPlugin is not null
        );

        if (actionPluginUnavailable)
        {
            await reportRoutingError(targetActionPluginId!);
            return;
        }

        if (actionPlugin is not null)
        {
            await executeActionPlugin(actionPlugin);
            return;
        }

        await insertText();
    }

    /// <summary>
    ///     Every terminal result is published, success or failure — a plugin that declares
    ///     failure must never be silently swallowed. <paramref name="publishFeedback" /> is
    ///     passed as a method group so this contract lives here, under test, instead of being
    ///     restated (and re-broken) at each call site.
    /// </summary>
    internal static async Task<ActionPluginExecutionResult> ExecuteActionPluginAsync(
        ActionPluginExecutionHost executionHost,
        IActionPlugin actionPlugin,
        string processedText,
        string capturedText,
        Func<ActionPluginExecutionResult, bool> publishFeedback,
        CancellableAction? action
    )
    {
        var result = await executionHost.ExecuteAsync(
            actionPlugin,
            processedText,
            new ActionContext(null, null, null, null, capturedText),
            null,
            action
        );

        // Discarded: the publisher declines while a live dictation owns the overlay,
        // which is its call to make, not a reason to withhold the result.
        _ = publishFeedback(result);
        return result;
    }

    /// <summary>
    ///     Runs the prompt action, streaming into the palette when present. A failed or empty
    ///     stream falls back to a batch request under the same rules as a dictation prompt. A user
    ///     abort propagates as <see cref="OperationCanceledException" />, an expired
    ///     <see cref="RequestDeadline" /> as <see cref="TimeoutException" />; neither sends again.
    /// </summary>
    internal async Task<string> RunActionAsync(
        PromptAction action,
        string capturedText,
        PromptPaletteWindow? window,
        string? memorySourceId,
        CancellationToken userToken
    )
    {
        using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(userToken);
        var requestToken = requestCts.Token;
        RestartDeadline();
        var retryBudget = new LlmRequestRetryBudget();

        try
        {
            var outcome = await DictationOrchestrator.RunPromptActionStreamWithFallbackAsync(
                DictationOrchestrator.ReadUnlessCanceledAsync(
                    ct => _processing.ProcessStreamingAsync(action, capturedText, ct: ct,
                        retryBudget: retryBudget, memorySourceId: memorySourceId),
                    requestToken),
                () =>
                {
                    RestartDeadline();
                    return DictationOrchestrator.WaitUnlessCanceledAsync(
                        ct => Task.Run(() => _processing.ProcessAsync(action, capturedText, ct: ct,
                            retryBudget: retryBudget, memorySourceId: memorySourceId), CancellationToken.None),
                        requestToken);
                },
                // Called at ~30 Hz while text arrives.
                accumulated =>
                {
                    RestartDeadline();
                    Dispatcher.UIThread.Post(() => window?.UpdateResult(accumulated));
                },
                requestToken,
                retryBudget
            );
            // A provider may end its stream normally when canceled, which leaves only part of the answer.
            requestToken.ThrowIfCancellationRequested();
            return outcome.Text;
        }
        catch (Exception ex) when (
            ClassifyCancellationOrigin(ex, userToken, requestToken)
            == PromptPaletteCancellationOrigin.UserCancellation
        )
        {
            throw new OperationCanceledException(userToken);
        }
        catch (Exception ex) when (
            ClassifyCancellationOrigin(ex, userToken, requestToken)
            == PromptPaletteCancellationOrigin.PrivateDeadline
        )
        {
            throw new TimeoutException("The AI service took too long to answer.", ex);
        }

        // ReSharper disable once AccessToDisposedClosure -- only runs inside the awaited request above.
        void RestartDeadline() => requestCts.CancelAfter(RequestDeadline);
    }

    internal static PromptPaletteCancellationOrigin ClassifyCancellationOrigin(
        Exception _,
        CancellationToken userToken,
        CancellationToken privateDeadlineToken
    )
    {
        if (userToken.IsCancellationRequested)
        {
            return PromptPaletteCancellationOrigin.UserCancellation;
        }

        return privateDeadlineToken.IsCancellationRequested
            ? PromptPaletteCancellationOrigin.PrivateDeadline
            : PromptPaletteCancellationOrigin.DependencyFault;
    }

    private static async Task CloseWindowAsync(PromptPaletteWindow? window)
    {
        if (window is null)
        {
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(window.ClosePalette);
    }

    private IActionPlugin? ResolveActionPlugin(PromptAction action)
    {
        if (string.IsNullOrWhiteSpace(action.TargetActionPluginId))
        {
            return null;
        }

        return _pluginManager.ActionPlugins.FirstOrDefault(plugin =>
            string.Equals(
                plugin.PluginId,
                action.TargetActionPluginId,
                StringComparison.OrdinalIgnoreCase
            )
            || string.Equals(
                plugin.ActionId,
                action.TargetActionPluginId,
                StringComparison.OrdinalIgnoreCase
            )
        );
    }

    internal static async Task ShowWarningAsync(string title, string message)
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            // A prompt action runs while another app has focus; GNOME stacks a window it denies
            // focus below the focused one, so without Topmost the error opens hidden behind it.
            var dialog = new MessageDialogWindow { Topmost = true };
            await dialog.ShowMessageAsync(title, message);
        });
    }

    /// <summary>A prompt action while it has no window of its own: Escape reaches it and the overlay shows it.</summary>
    private sealed class BackgroundRun(
        PromptPaletteService owner, PromptAction action, OverlayRequester requester, Action? onEnded = null) : IDisposable
    {
        private readonly DictationCancellationTracker _cancellation = owner._dictation.Cancellation;
        private int _ended;
        private OverlayPresentationToken? _overlayToken;

        internal CancellableJob Job { get; } = owner._dictation.Cancellation.BeginJob();
        internal CancellationToken Token => Job.Token;

        internal void ShowProgress()
        {
            _overlayToken ??= owner._overlayCoordinator.Acquire(requester);
            owner._overlayCoordinator.Show(_overlayToken, new DictationOverlayState
            {
                IsOverlayVisible = true,
                StatusText = Loc.Instance.GetString("Overlay.RunningPromptAction", action.Name),
            });
        }

        /// <summary>From here on Escape reaches only an action plugin: stopping halfway could leave part of the text.</summary>
        internal void Commit()
        {
            if (!_cancellation.TryCommit(Job))
            {
                throw new OperationCanceledException(Token);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _ended, 1) == 1)
            {
                return;
            }

            _cancellation.End(Job);
            if (_overlayToken is not null)
            {
                owner._overlayCoordinator.Release(_overlayToken);
            }

            onEnded?.Invoke();
        }
    }
}

internal enum PromptPaletteCancellationOrigin
{
    UserCancellation,
    PrivateDeadline,
    DependencyFault,
}
