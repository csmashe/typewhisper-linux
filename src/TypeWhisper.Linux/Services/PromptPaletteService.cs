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
    private readonly PluginManager _pluginManager;
    private readonly PromptProcessingService _processing;
    private readonly IPromptActionService _promptActions;
    private readonly RecentTranscriptionStore _recentTranscriptions;
    private readonly IServiceProvider _services;
    private readonly TextInsertionService _textInsertion;

    internal static string NoProviderMessage =>
        Loc.Instance["Prompts.NoProviderConfigure"];

    /// <summary>Limit for one request; settable for tests.</summary>
    internal TimeSpan RequestDeadline { get; set; } = TimeSpan.FromSeconds(60);

    private bool _opening;
    private int _activeRuns;

    public PromptPaletteService(
        IServiceProvider services,
        IPromptActionService promptActions,
        PromptProcessingService processing,
        TextInsertionService textInsertion,
        RecentTranscriptionStore recentTranscriptions,
        PluginManager pluginManager,
        ActiveWindowService activeWindow,
        ActionPluginExecutionHost actionPluginExecutionHost,
        DictationOrchestrator dictation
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

        var targetWindowId = _activeWindow.GetActiveWindowId();
        // xdotool can't see native Wayland windows, so only the compositor snapshot can tell
        // that focus moved to another window during the LLM call.
        var targetWindow = await CaptureWindowSnapshotAsync(_activeWindow.GetActiveWindowSnapshotAsync);

        Interlocked.Increment(ref _activeRuns);
        try
        {
            var captured = await _textInsertion.CaptureSelectedTextAsync();
            if (string.IsNullOrWhiteSpace(captured))
            {
                return;
            }

            // No palette window: streaming has no UI sink (null → no-op renders),
            // but the result still streams + falls back to batch before configured delivery.
            await ExecuteActionAsync(action, captured, null, targetWindowId, targetWindow, memorySourceId);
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

        await ExecuteActionAsync(selectedAction, capturedText, window, targetWindowId, targetWindow, null);
    }

    private async Task ExecuteActionAsync(
        PromptAction action,
        string capturedText,
        PromptPaletteWindow? window,
        string? targetWindowId,
        ActiveWindowSnapshot? targetWindow,
        string? memorySourceId
    )
    {
        if (_processing.HasNoProviderForRequest(action.ProviderOverride))
        {
            await CloseWindowAsync(window);
            await ShowWarningAsync(
                "TypeWhisper",
                NoProviderMessage
            );
            return;
        }

        // userCts is tripped only by a genuine user abort (Escape/palette close).
        // Kept separate from timeout budgets so an abort skips insertion AND batch
        // fallback, while a streaming stall (no user action) still falls back to batch.
        using var userCts = new CancellationTokenSource();
        if (window is not null)
        {
            await Dispatcher.UIThread.InvokeAsync(() => window.AttachRunCancellation(userCts));
        }

        string result;
        var focusReturned = false;
        try
        {
            result = await RunActionAsync(action, capturedText, window, memorySourceId, userCts.Token);

            // Only while the palette still has the focus: a user who moved on keeps the app they went to.
            if (window is not null && await Dispatcher.UIThread.InvokeAsync(() => window.IsActive))
            {
                await _focus.ActivateAsync(targetWindow);
                focusReturned = true;
            }

            // Don't paste a result the user aborted while it was being finalized.
            userCts.Token.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (
            ClassifyCancellationOrigin(ex, userCts.Token, CancellationToken.None)
            == PromptPaletteCancellationOrigin.UserCancellation
        )
        {
            // Genuine user abort — best effort, no insertion.
            await CloseWindowAsync(window);
            return;
        }
        catch (PromptPaletteDeadlineException)
        {
            // Private batch/action deadline — bounded quiet exit, no insertion.
            await CloseWindowAsync(window);
            return;
        }
        catch (Exception ex)
        {
            await CloseWindowAsync(window);
            Debug.WriteLine($"[PromptPalette] Prompt processing failed: {ex}");
            await ShowWarningAsync("TypeWhisper", $"Prompt processing failed: {ex.Message}");
            return;
        }

        // Delivery phase. Closing the palette trips userCts (PromptPaletteWindow.OnClosed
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
                () => InsertResultAsync(result, targetWindowId, targetWindow, focusReturned),
                async resolvedActionPlugin =>
                {
                    // Unlinked: userCts is dead once the palette closed; the plugin's
                    // only budget is this private deadline.
                    using var execCts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                    try
                    {
                        await ExecuteActionPluginAsync(
                            _actionPluginExecutionHost,
                            resolvedActionPlugin,
                            result,
                            capturedText,
                            _dictation.TryPublishActionFeedback,
                            execCts.Token
                        );
                    }
                    catch (Exception ex) when (
                        ClassifyCancellationOrigin(ex, CancellationToken.None, execCts.Token)
                        == PromptPaletteCancellationOrigin.PrivateDeadline
                    )
                    {
                        // Private action deadline — bounded quiet exit.
                    }
                },
                async targetActionPluginId =>
                {
                    Debug.WriteLine(
                        $"[PromptPalette] Configured action plugin '{targetActionPluginId}' is unavailable."
                    );
                    await ShowWarningAsync(
                        "TypeWhisper",
                        Loc.Instance.GetString(
                            "PromptPalette.ActionPluginUnavailable",
                            targetActionPluginId
                        )
                    );
                }
            );
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[PromptPalette] Prompt processing failed: {ex}");
            await ShowWarningAsync("TypeWhisper", $"Prompt processing failed: {ex.Message}");
        }
    }

    private async Task InsertResultAsync(
        string result,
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

        var left = !focused;
        InsertionResult insertion;
        if (focused)
        {
            var check = _focus.StillFocusedCheck(isWayland ? null : targetWindowId, hasTargetWindow ? targetWindow : null);
            insertion = await _textInsertion.InsertTextAsync(
                new TextInsertionRequest(
                    result,
                    TargetWindowId: targetWindowId,
                    TargetStillFocused: check is null ? null : async () => !(left = !await check())
                )
            );
        }
        else
        {
            insertion = await _textInsertion.InsertTextAsync(result, autoPaste: false);
        }

        if (left)
        {
            Trace.WriteLine("[PromptPalette] Auto paste fell back to clipboard: focus moved off the prompt's window.");
        }

        if (insertion is InsertionResult.Failed or InsertionResult.MissingClipboardTool or InsertionResult.MissingPasteTool)
        {
            await ReportLostResultAsync(
                result,
                left ? "PromptPalette.FocusChangedNotCopied" : "RecentTranscriptions.InsertionFailed"
            );
        }
        else if (left && insertion is InsertionResult.CopiedToClipboard)
        {
            await ShowWarningAsync("TypeWhisper", Loc.Instance["PromptPalette.FocusChangedCopied"]);
        }
    }

    // Kept in memory like a dictation, so "Copy last transcription" still finds the answer.
    private Task ReportLostResultAsync(string result, string messageKey)
    {
        _recentTranscriptions.RecordTranscription(Guid.NewGuid().ToString(), result, DateTime.UtcNow, null, null);
        return ShowWarningAsync(
            "TypeWhisper",
            $"{Loc.Instance[messageKey]}\n\n{Loc.Instance["PromptPalette.ResultKept"]}"
        );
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
        CancellationToken cancellationToken
    )
    {
        var result = await executionHost.ExecuteAsync(
            actionPlugin,
            processedText,
            new ActionContext(null, null, null, null, capturedText),
            null,
            cancellationToken
        );

        // Discarded: the publisher declines while a live dictation owns the overlay,
        // which is its call to make, not a reason to withhold the result.
        _ = publishFeedback(result);
        return result;
    }

    /// <summary>
    ///     Runs the prompt action, streaming into the palette when present. A user
    ///     abort propagates as <see cref="OperationCanceledException" /> with no
    ///     fallback; a streaming fault, empty stream, or unforced timeout falls back
    ///     to a fresh batch request so a broken streaming path still degrades gracefully,
    ///     unless the provider did not stream and the batch request would be the same one.
    /// </summary>
    internal async Task<string> RunActionAsync(
        PromptAction action,
        string capturedText,
        PromptPaletteWindow? window,
        string? memorySourceId,
        CancellationToken userToken
    )
    {
        // Stream into the palette at ~30 Hz; the pump marshals each flush to the UI thread.
        var pump = new LlmStreamPump(accumulated =>
            Dispatcher.UIThread.Post(() => window?.UpdateResult(accumulated))
        );

        using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(userToken);
        streamCts.CancelAfter(RequestDeadline);
        var retryBudget = new LlmRequestRetryBudget();

        string streamed;
        try
        {
            streamed = await pump.RunAsync(
                _processing.ProcessStreamingAsync(action, capturedText, ct: streamCts.Token,
                    retryBudget: retryBudget, memorySourceId: memorySourceId),
                streamCts.Token
            );
        }
        catch (Exception ex) when (
            ClassifyCancellationOrigin(ex, userToken, streamCts.Token)
            == PromptPaletteCancellationOrigin.UserCancellation
        )
        {
            throw new OperationCanceledException(userToken);
        }
        catch (Exception ex) when (
            ClassifyCancellationOrigin(ex, userToken, streamCts.Token)
            == PromptPaletteCancellationOrigin.PrivateDeadline
        )
        {
            if (!retryBudget.RequestStreamed)
            {
                throw new PromptPaletteDeadlineException("Prompt processing timed out.", ex);
            }

            // Streaming timed out (no user cancel) — fall back to batch.
            return await BatchAsync(action, capturedText, memorySourceId, userToken);
        }

        if (!retryBudget.RequestStreamed)
        {
            pump.ThrowIfFaulted();
            return streamed;
        }

        pump.ThrowIfNonRetryableFault();

        // Fall back to batch when the pump faulted or yielded nothing. A single
        // empty chunk (bulk-yield path) still sets ReceivedAnyChunk so it is not re-run.
        return pump.Faulted || !pump.ReceivedAnyChunk
            ? await BatchAsync(action, capturedText, memorySourceId, userToken)
            : streamed;
    }

    private async Task<string> BatchAsync(
        PromptAction action,
        string capturedText,
        string? memorySourceId,
        CancellationToken userToken
    )
    {
        // Fresh timeout so a streaming attempt that burned its budget doesn't starve the batch.
        using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(userToken);
        batchCts.CancelAfter(RequestDeadline);
        try
        {
            return await _processing.ProcessAsync(action, capturedText, ct: batchCts.Token,
                memorySourceId: memorySourceId);
        }
        catch (Exception ex) when (
            ClassifyCancellationOrigin(ex, userToken, batchCts.Token)
            == PromptPaletteCancellationOrigin.UserCancellation
        )
        {
            throw new OperationCanceledException(userToken);
        }
        catch (Exception ex) when (
            ClassifyCancellationOrigin(ex, userToken, batchCts.Token)
            == PromptPaletteCancellationOrigin.PrivateDeadline
        )
        {
            throw new PromptPaletteDeadlineException(
                "Prompt batch processing timed out.",
                ex
            );
        }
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

    private sealed class PromptPaletteDeadlineException(string message, Exception innerException)
        : TimeoutException(message, innerException);
}

internal enum PromptPaletteCancellationOrigin
{
    UserCancellation,
    PrivateDeadline,
    DependencyFault,
}
