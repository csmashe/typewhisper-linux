using System.Diagnostics;
using System.Text;
using System.Text.Json;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services.ActiveWindow;
using TypeWhisper.Linux.Services.Insertion;
using TypeWhisper.PluginSDK.Processes;

namespace TypeWhisper.Linux.Services;

public enum InsertionResult
{
    Pasted,
    Typed,
    CopiedToClipboard,
    NoText,
    ActionHandled,
    ActionFailed,
    MissingClipboardTool,
    MissingPasteTool,
    Failed,
    ActionUnavailable,
}

/// <summary>
///     Why the insertion fell back from direct paste/type to the clipboard.
///     Drives the wording of the fallback popup so we can tell the user
///     "set up ydotool" instead of the generic "paste with Ctrl+V".
/// </summary>
public enum InsertionFailureReason
{
    None,
    WtypeCompositorUnsupported,
    YdotoolSocketUnreachable,
    NoWaylandTypingTool,
    FocusFailed,
    PasteRetriesExhausted,
    PartialTypingFailure,
    LockedFieldUnavailable,
    WtypeXWaylandTarget,
    NonAsciiTypingUnavailable,
    WtypeGtk3PasteTarget,
    TextTooLongToType,
    WtypeTargetUnverified,
    SessionLocked,
}

public sealed record TextInsertionRequest(
    string Text,
    bool AutoPaste = true,
    string? TargetWindowId = null,
    string? TargetProcessName = null,
    string? TargetWindowTitle = null,
    bool AutoEnter = false,
    TextInsertionStrategy Strategy = TextInsertionStrategy.Auto,
    LockedFocusTarget? LockedFocusTarget = null,
    // Rechecked right before the keystrokes, before each paste retry and before Enter.
    Func<Task<bool>>? TargetStillFocused = null,
    // Runs right before the first text is copied or typed, and again before a fallback. May throw to give up.
    Action? OnDelivering = null,
    CancellationToken CancelWaiting = default
);

/// <summary>
///     Text insertion on Linux. The dispatch logic is a per-compositor
///     ordered backend chain: on GNOME / KDE Wayland we prefer ydotool
///     (since their compositors omit the wtype protocol), on wlroots
///     derivatives wtype keeps its first-tried slot. Every backend attempt
///     updates <see cref="LastFailureReason" /> so the orchestrator can
///     surface a setup hint instead of the generic "paste manually" popup
///     when fallback is the result of a known, fixable misconfiguration.
/// </summary>
public sealed class TextInsertionService
{
    private const int PasteAttemptCount = 3;

    // Characters typed between two focus checks, so the most that reach a window the user switches to
    // is about 0.1 s of xdotool typing (twice that where the check overlaps the typing).
    private const int TypingPieceLength = 20;

    // How long typing waits for a held modifier: 100 polls are two seconds.
    private const int MaxModifierPolls = 100;
    private static readonly TimeSpan s_modifierPollDelay = TimeSpan.FromMilliseconds(20);
    private const string ClipboardNonTextCouldNotRestoreMessage =
        "Clipboard preservation skipped: the previous clipboard offered a non-text format (e.g. an image or file list) that cannot be captured as plain text, so it was replaced and could not be restored.";
    // Both call sites reach here after the dictated text is already on the clipboard, so the
    // message must not imply the previous content survived.
    private const string ClipboardRichRestoreSkippedMessage =
        "Clipboard preservation skipped: the previous clipboard also offered a richer, non-text format (e.g. HTML) that a plain-text restore would have lost, so it was not restored. The clipboard now holds the dictated text — copy the original content again if you still need it.";
    // Neither restore message states what the clipboard holds: nothing read it back.
    private const string ClipboardRichRestoreFailedMessage =
        "Clipboard preservation failed: the previous clipboard also offered a richer, non-text format (e.g. HTML), and putting it back failed, so it was not restored. Copy the original content again if you still need it.";
    private const string ClipboardFormatsUnknownRestoreSkippedMessage =
        "Clipboard preservation skipped: the clipboard's formats could not be listed, so TypeWhisper could not rule out a newer copy and did not restore the previous clipboard.";
    private const string ClipboardUnprovableRestoreSkippedMessage =
        "Clipboard preservation skipped: the clipboard no longer reads back as text — another app may have replaced it with an image or file list — so the previous text was not restored over it.";
    private const string ClipboardRichRestoreLossyMessage =
        "Clipboard preservation was lossy: the previous clipboard also offered a richer, non-text format (e.g. HTML) that could not be restored; only its plain-text content was restored.";
    private static readonly TimeSpan s_focusDelay = TimeSpan.FromMilliseconds(100);

    // After the paste chord we hold our text on the clipboard this long before restoring the user's
    // previous content. On Wayland the target reads the clipboard asynchronously, so restoring
    // too soon races the paste: the app reads back the restored (old) content and nothing lands.
    // 200 ms was marginal for GTK apps and lost the race outright once accessibility is active
    // (AT-SPI makes the app do extra per-event work, delaying its clipboard read) — e.g. the
    // target-app correction-learning feature. 500 ms comfortably covers GTK4's async paste.
    private static readonly TimeSpan s_clipboardRestoreDelayDefault = TimeSpan.FromMilliseconds(500);

    // KDE Plasma's Klipper races us when restoring the clipboard — the
    // ~600 ms delay matches what OpenWhispr landed after the same race.
    private static readonly TimeSpan s_clipboardRestoreDelayKde = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan s_pasteRetryDelay = TimeSpan.FromMilliseconds(75);

    // Pre-paste readiness: wl-copy forks a child to own the selection, and until that
    // child is actually serving, GTK's async paste read finds nothing (or the user's
    // stale previous clipboard when wl-copy silently died) and inserts nothing. Verify
    // the clipboard serves OUR text before sending the keystroke — happy path is a
    // single ~20-50 ms read; the retry delay only accrues while the serve is late.
    private const int ClipboardVerifyAttempts = 4;
    private static readonly TimeSpan s_clipboardVerifyRetryDelay = TimeSpan.FromMilliseconds(40);

    // How long the event-driven restore waits for a positive "text landed" signal
    // before falling back to the fixed floor delay above.
    private static readonly TimeSpan s_pasteConfirmTimeout = TimeSpan.FromSeconds(2);

    // Env-gated per-paste diagnostics (TW_PASTE_DIAG=1): verify attempts, restore
    // gate (confirmed vs floor) + elapsed, and whether AT-SPI knew a focused element
    // at paste time — the signal that would justify a future pre-paste focus gate.
    private static readonly bool s_pasteDiagEnabled =
        Environment.GetEnvironmentVariable("TW_PASTE_DIAG") == "1";

    private readonly IAtSpiEventClient? _atSpiClient;
    private readonly IErrorLogService? _errorLog;
    private readonly Func<bool> _inputAllowed;
    private readonly Func<bool> _isRecording;
    private readonly Func<bool> _learningConsent;
    private readonly IPasteConfirmationSource? _pasteConfirmation;
    private readonly Func<bool> _preserveClipboard;

    private readonly ITextInsertionPlatform _platform;

    // Held for a whole insertion (typing, or clipboard snapshot through restore) and for a
    // selection probe, so dictation, paste-last, palette, prompt action and transform output
    // never interleave keystrokes or clipboard contents.
    private readonly SemaphoreSlim _insertionGate = new(1, 1);

    // DI-preferred ctor: passes the shared SystemCommandAvailabilityService so the platform
    // subscribes to snapshot refreshes and rebuilds its chain live after ydotool setup —
    // without this the singleton's chain is frozen at startup and ydotool changes need a restart.
    public TextInsertionService(
        IErrorLogService errorLog,
        SystemCommandAvailabilityService commands,
        IPasteConfirmationSource? pasteConfirmation = null,
        IProcessRunner? processRunner = null,
        Func<bool>? isAnotherSessionRecording = null,
        IAtSpiEventClient? atSpiClient = null,
        Func<bool>? learningConsent = null,
        Func<bool>? inputAllowed = null,
        Func<bool>? preserveClipboard = null
    )
        : this(
            new LinuxTextInsertionPlatform(commands, processRunner, inputAllowed),
            errorLog,
            pasteConfirmation,
            isAnotherSessionRecording,
            atSpiClient,
            learningConsent,
            inputAllowed,
            preserveClipboard
        )
    {
    }

    internal TextInsertionService(
        ITextInsertionPlatform platform,
        IErrorLogService? errorLog = null,
        IPasteConfirmationSource? pasteConfirmation = null,
        Func<bool>? isAnotherSessionRecording = null,
        IAtSpiEventClient? atSpiClient = null,
        Func<bool>? learningConsent = null,
        Func<bool>? inputAllowed = null,
        Func<bool>? preserveClipboard = null
    )
    {
        _platform = platform;
        _atSpiClient = atSpiClient;
        _errorLog = errorLog;
        _pasteConfirmation = pasteConfirmation;
        _isRecording = isAnotherSessionRecording ?? (static () => false);
        _learningConsent = learningConsent ?? (static () => true);
        _inputAllowed = inputAllowed ?? (static () => true);
        _preserveClipboard = preserveClipboard ?? (static () => true);
    }

    /// <summary>
    ///     Reason the most recent insertion fell back to the clipboard, or
    ///     <see cref="InsertionFailureReason.None" /> after a successful
    ///     paste/type. Read by <c>DictationOrchestrator</c> immediately
    ///     after each <see cref="InsertTextAsync(TextInsertionRequest)" />
    ///     so the value is single-consumer in practice.
    /// </summary>
    public InsertionFailureReason LastFailureReason { get; private set; } =
        InsertionFailureReason.None;

    // Whether the last direct-typing attempt may have delivered part of the text
    // before aborting. Both the clipboard-fallback suppression and the
    // orchestrator's completion message key on this fact rather than on
    // LastFailureReason: a structural reason (e.g. ydotool socket unreachable) can be
    // recorded before the partial-delivery abort, so the reason value alone can't tell
    // whether a prefix already landed. Reset per request.
    public bool LastTypingDeliveredPartialText { get; private set; }

    // true = restored and still eligible; false = the field cannot be restored (callers fall back);
    // null = consent was withdrawn while the restore was in flight (callers proceed as if no field had been locked).
    private async Task<bool?> RestoreLockedFocusAsync(
        LockedFocusTarget lockedTarget, string? targetWindowId, bool allowGrab = true)
    {
        if (!_learningConsent())
        {
            return null;
        }

        if (_atSpiClient?.IsRunning != true)
            return false;

        if (lockedTarget.Element is not { } target)
        {
            return lockedTarget.WindowOnly ? await IsWindowFallbackSafeAsync(lockedTarget, targetWindowId) : false;
        }

        if (!target.IsValid)
            return false;

        var focused = await _atSpiClient.IsElementFocusedAsync(target);
        if (!_learningConsent())
            return null;

        if (!_atSpiClient.IsRunning || focused is null)
            return false;

        // A field in a hidden browser tab can still claim focus. Only try to
        // restore a field that explicitly lost it, never one that disagrees
        // with a newer event despite reporting itself focused.
        if (focused.Value)
            return await IsLockableIfConsentedAsync(target);

        if (!allowGrab || _isRecording() || !await _atSpiClient.TryGrabFocusAsync(target))
            return false;

        await _platform.DelayAsync(s_focusDelay);
        if (!_learningConsent())
            return null;

        if (!IsTrackedFocus(target) || await _atSpiClient.IsElementFocusedAsync(target) != true)
            return false;

        return _learningConsent() ? await IsLockableIfConsentedAsync(target) : null;
    }

    private bool IsTrackedFocus(AtSpiElementRef target) =>
        _atSpiClient?.IsRunning == true && _atSpiClient.CurrentFocusedElement == target;

    // Retries and Enter may follow a long wait. The user may have switched
    // fields meanwhile, so never grab focus again for these later keystrokes.
    private async Task<bool> CanContinueInputAsync(LockedFocusTarget? lockedTarget, string? targetWindowId) =>
        lockedTarget is null || await RestoreLockedFocusAsync(lockedTarget, targetWindowId, allowGrab: false) is not false;

    // The window check comes last because the user can switch windows during the field reads. It can wait too,
    // so the listener must still be running and the focused field unchanged after it.
    private async Task<bool> CanSendEnterAsync(
        LockedFocusTarget? lockedTarget, string? targetWindowId, Func<Task<bool>>? targetStillFocused)
    {
        var focused = _atSpiClient?.CurrentFocusedElement;
        if (!await CanContinueInputAsync(lockedTarget, targetWindowId))
        {
            return false;
        }

        return await IsStillTargetedAsync(targetStillFocused)
               && (lockedTarget is null || !_learningConsent()
                   || (_atSpiClient?.IsRunning == true && _atSpiClient.CurrentFocusedElement == focused));
    }

    // No field was found at recording start, so its window stands in for one: a field focused in it
    // since must be positively not a password field, and the window must hold focus once it has been restored.
    private async Task<bool?> IsWindowFallbackSafeAsync(LockedFocusTarget lockedTarget, string? targetWindowId)
    {
        // A stopped listener can no longer report a password field gaining focus.
        if (!_atSpiClient!.IsRunning)
        {
            return false;
        }

        var focused = _atSpiClient.CurrentFocusedElement;
        if (focused is { } element)
        {
            var password = await _atSpiClient.IsPasswordFieldAsync(element);
            if (!_learningConsent())
            {
                return null;
            }

            if (password != false)
            {
                return false;
            }
        }

        // Checked after the role read so focus can't leave the window during it. Wayland reports no
        // active id here, so the compositor check carried by the lock decides there.
        var windowFocused = (string.IsNullOrEmpty(targetWindowId)
                             || _platform.GetActiveWindowId() is not { } activeWindowId
                             || activeWindowId == targetWindowId)
                            && (lockedTarget.IsWindowStillFocused is null || await lockedTarget.IsWindowStillFocused());

        // Any focus change during the reads above means the checked field may not be the one pasted into.
        return windowFocused && _atSpiClient.IsRunning && _atSpiClient.CurrentFocusedElement == focused;
    }

    // Fail-closed: positively not a password field AND positively editable, re-reading consent
    // between the two AT-SPI reads.
    private async Task<bool?> IsLockableIfConsentedAsync(AtSpiElementRef target)
    {
        if (!IsTrackedFocus(target))
            return false;

        // An unsafe or unknown verdict still rules out input if consent was
        // withdrawn during the call. Never issue a further read after withdrawal.
        if (await _atSpiClient!.IsPasswordFieldAsync(target) != false)
            return false;
        if (!_learningConsent())
            return null;
        if (!IsTrackedFocus(target))
            return false;

        if (await _atSpiClient.IsElementEditableAsync(target) != true)
            return false;

        return _learningConsent() ? IsTrackedFocus(target) : null;
    }

    public async Task<InsertionResult> InsertTextAsync(
        string text,
        bool autoPaste = true,
        string? targetWindowId = null,
        string? targetProcessName = null,
        string? targetWindowTitle = null,
        bool autoEnter = false,
        TextInsertionStrategy strategy = TextInsertionStrategy.Auto
    )
    {
        return await InsertTextAsync(
            new TextInsertionRequest(
                text,
                autoPaste,
                targetWindowId,
                targetProcessName,
                targetWindowTitle,
                autoEnter,
                strategy
            )
        );
    }

    public async Task<InsertionResult> InsertTextAsync(TextInsertionRequest request)
    {
        var queued = !await _insertionGate.WaitAsync(0);
        if (queued)
        {
            await _insertionGate.WaitAsync(request.CancelWaiting);
        }

        try
        {
            // The caller verified focus before queueing. With neither a window id to re-activate nor a focus
            // check before the keystrokes, focus may have moved while this waited, so only copy the text.
            // ReSharper disable once InvertIf -- inverting would duplicate the single insertion call below.
            if (queued
                && string.IsNullOrEmpty(request.TargetWindowId)
                && request.TargetStillFocused is null
                && (request.AutoPaste || request.AutoEnter))
            {
                LogInsertionFallback("Auto paste fell back to clipboard: the insertion waited for another and its target cannot be re-activated.");
                request = request with { AutoPaste = false, AutoEnter = false };
            }

            return await InsertTextCoreAsync(request);
        }
        finally
        {
            _insertionGate.Release();
        }
    }

    private async Task<InsertionResult> InsertTextCoreAsync(TextInsertionRequest request)
    {
        LastFailureReason = InsertionFailureReason.None;
        LastTypingDeliveredPartialText = false;
        request = request with { TargetStillFocused = LatchOnceLeft(request.TargetStillFocused) };

        var text = request.Text;
        var autoPaste = request.AutoPaste;
        var targetWindowId = request.TargetWindowId;
        var targetProcessName = request.TargetProcessName;
        var targetWindowTitle = request.TargetWindowTitle;
        var autoEnter = request.AutoEnter;
        var strategy = request.Strategy;

        // Callers check for a locked session before inserting, but this may have waited on the
        // insertion gate since; never synthesize keystrokes into a lock screen.
        if ((autoPaste || autoEnter) && !_inputAllowed())
        {
            LogInsertionFallback("Auto paste fell back to clipboard: the session was locked while the insertion waited.");
            autoPaste = false;
            autoEnter = false;
        }

        if (string.IsNullOrEmpty(text))
        {
            return autoEnter
                ? await SendEnterOnlyAsync(targetWindowId, request.LockedFocusTarget, request.TargetStillFocused)
                : InsertionResult.NoText;
        }

        if (strategy is TextInsertionStrategy.CopyOnly)
        {
            autoPaste = false;
        }

        var targetIsTerminal = IsTerminalApp(targetProcessName);
        var requiresSafeTerminalPaste =
            autoPaste && targetIsTerminal && ContainsLineBreak(text);
        var pasteShortcut = targetIsTerminal ? "Ctrl+Shift+V" : "Ctrl+V";

        // Decide for the entire insertion before typing even the first line. A forced
        // typing preference must not turn a long dictation into a paste or an Enter.
        var tooLongToType = text.Length > _platform.MaxDirectTypingLength;
        if (tooLongToType && autoPaste && strategy is TextInsertionStrategy.DirectTyping)
        {
            LastFailureReason = InsertionFailureReason.TextTooLongToType;
            return await CopyInsteadOfTypingAsync(text, request.OnDelivering);
        }

        if (autoPaste && !_platform.IsPasteAvailable)
        {
            LastFailureReason = InsertionFailureReason.NoWaylandTypingTool;
            return InsertionResult.MissingPasteTool;
        }

        var shouldTypeDirectly =
            autoPaste
            && !tooLongToType
            // Shift+Return is still Return in ordinary terminal protocols, so direct-typing
            // multiline text can submit each partial line as a shell command — overriding
            // even an explicit DirectTyping preference.
            && !requiresSafeTerminalPaste
            && strategy switch
            {
                TextInsertionStrategy.DirectTyping => true,
                TextInsertionStrategy.ClipboardPaste => false,
                // ydotool and xdotool can drop non-ASCII yet exit 0, so such text is pasted instead.
                _ => (ShouldTypeDirectly(targetProcessName, targetWindowTitle)
                      && (IsAsciiSafe(text) || _platform.CanTypeNonAscii))
                     // On Wayland without xdotool, process/title are null; defaulting to paste
                     // hits terminals (readline quoted-insert), vim, and Claude Code's image-paste.
                     // Direct typing via ydotool is universal — BUT only for ASCII: ydotool
                     // synthesizes evdev keycodes via the keyboard layout, so non-ASCII chars
                     // can silently render as the wrong glyph on non-US layouts.
                     || (
                         string.IsNullOrEmpty(targetProcessName)
                         && string.IsNullOrEmpty(targetWindowTitle)
                         && _platform.PrefersDirectTypingForUnknownTarget
                         && IsAsciiSafe(text)
                     ),
            };

        if (shouldTypeDirectly)
        {
            // Both xdotool and ydotool can drop characters and still exit successfully.
            // Restrict the entire request before any prefix or line break can be typed.
            var unicodeBackendsOnly = !IsAsciiSafe(text);
            var directResult = await TypeTextAsync(
                text,
                targetWindowId,
                autoEnter,
                request.LockedFocusTarget,
                unicodeBackendsOnly,
                request.TargetStillFocused,
                request.OnDelivering
            );
            var copyWithoutPaste = LastFailureReason is InsertionFailureReason.WtypeXWaylandTarget
                or InsertionFailureReason.WtypeTargetUnverified or InsertionFailureReason.SessionLocked
                || (strategy is TextInsertionStrategy.DirectTyping
                    && LastFailureReason is InsertionFailureReason.YdotoolSocketUnreachable);
            if (
                (copyWithoutPaste || (strategy is TextInsertionStrategy.DirectTyping && unicodeBackendsOnly))
                && directResult is InsertionResult.Failed
                && !LastTypingDeliveredPartialText
                && LastFailureReason
                    is not (InsertionFailureReason.FocusFailed or InsertionFailureReason.LockedFieldUnavailable)
            )
            {
                // Nothing was typed. Preserve specific diagnostics, including a stale ydotool
                // socket when wtype was skipped. Copy rather than paste, since the user chose
                // typing over a paste shortcut.
                if (!copyWithoutPaste && _platform.HasAsciiOnlyTypingBackend)
                {
                    LastFailureReason = InsertionFailureReason.NonAsciiTypingUnavailable;
                }

                LogInsertionFallback("Direct typing fell back to clipboard: no suitable typing backend.");
                return await CopyInsteadOfTypingAsync(text, request.OnDelivering);
            }

            if (
                strategy is TextInsertionStrategy.DirectTyping
                || directResult is not InsertionResult.Failed
                || LastFailureReason == InsertionFailureReason.LockedFieldUnavailable
                // Partial delivery already happened under the failed backend; falling
                // through would clipboard-paste the complete text again and duplicate
                // the prefix that's already in the target app. (Keyed on the delivery
                // fact, not LastFailureReason — see the property comment.)
                || LastTypingDeliveredPartialText
            )
            {
                return directResult;
            }
        }

        if (!_platform.IsClipboardSetAvailable)
        {
            return InsertionResult.MissingClipboardTool;
        }

        return await InsertViaClipboardAsync(
            request with { AutoEnter = autoEnter },
            text,
            autoPaste,
            targetIsTerminal,
            requiresSafeTerminalPaste,
            pasteShortcut
        );
    }

    private async Task<InsertionResult> InsertViaClipboardAsync(
        TextInsertionRequest request,
        string text,
        bool autoPaste,
        bool targetIsTerminal,
        bool requiresSafeTerminalPaste,
        string pasteShortcut
    )
    {
        var targetWindowId = request.TargetWindowId;
        var autoEnter = request.AutoEnter;
        var previousClipboard = await _platform.TryGetClipboardTextAsync();
        var previousClipboardHasNonTextFormats =
            await _platform.ClipboardHasNonTextFormatsAsync();
        // An X11 owner can offer an image or HTML without any plain-text target.
        var previousRichFormats = autoPaste && previousClipboardHasNonTextFormats
            ? await _platform.TryCaptureRichClipboardAsync()
            : null;
        request.OnDelivering?.Invoke();
        if (!await _platform.SetClipboardTextAsync(text))
        {
            return InsertionResult.Failed;
        }

        if (!autoPaste)
        {
            return InsertionResult.CopiedToClipboard;
        }

        // xterm binds no key to paste CLIPBOARD by default: Ctrl+Shift+V arrives as ^V and
        // Shift+Insert pastes PRIMARY, so either would lose the text behind a false Pasted.
        if (IsXterm(request.TargetProcessName))
        {
            LogInsertionFallback("Auto paste fell back to clipboard: xterm has no default clipboard-paste shortcut.");
            return requiresSafeTerminalPaste
                ? await HandleTerminalMultilinePasteFailureAsync(
                    text,
                    previousClipboard,
                    previousClipboardHasNonTextFormats
                )
                : InsertionResult.CopiedToClipboard;
        }

        if (!await FocusTargetWindowAsync(targetWindowId))
        {
            LastFailureReason = InsertionFailureReason.FocusFailed;
            LogInsertionFallback(
                "Auto paste fell back to clipboard: target window could not be focused."
            );
            return requiresSafeTerminalPaste
                ? await HandleTerminalMultilinePasteFailureAsync(
                    text,
                    previousClipboard,
                    previousClipboardHasNonTextFormats
                )
                : InsertionResult.CopiedToClipboard;
        }

        if (!await VerifyClipboardServesAsync(text))
        {
            LogInsertionFallback(
                "Auto paste fell back to clipboard: the clipboard never served the dictated text, "
                + $"so {pasteShortcut} was not sent (it would have pasted nothing or stale content)."
            );
            return requiresSafeTerminalPaste
                ? await HandleTerminalMultilinePasteFailureAsync(
                    text,
                    previousClipboard,
                    previousClipboardHasNonTextFormats
                )
                : InsertionResult.CopiedToClipboard;
        }

        if (
            request.LockedFocusTarget is { } lockedTarget
            && await RestoreLockedFocusAsync(lockedTarget, targetWindowId) is false
        )
        {
            LastFailureReason = InsertionFailureReason.LockedFieldUnavailable;
            LogInsertionFallback(
                "Auto paste fell back to clipboard: the field focused at recording start could not be restored."
            );
            return requiresSafeTerminalPaste && await IsStillTargetedAsync(request.TargetStillFocused)
                ? await HandleTerminalMultilinePasteFailureAsync(
                    text,
                    previousClipboard,
                    previousClipboardHasNonTextFormats
                )
                : InsertionResult.CopiedToClipboard;
        }

        // A target the user left keeps the dictation on the clipboard, multiline terminal text included.
        if (!await IsStillTargetedAsync(request.TargetStillFocused))
        {
            LastFailureReason = InsertionFailureReason.FocusFailed;
            LogInsertionFallback($"Auto paste fell back to clipboard: focus left the target before {pasteShortcut}.");
            return InsertionResult.CopiedToClipboard;
        }

        if (s_pasteDiagEnabled)
        {
            var focusKnown = _pasteConfirmation?.HasFocusedElement;
            PasteDiag(
                $"focused element known at {pasteShortcut}: {focusKnown?.ToString() ?? "n/a (AT-SPI not running)"}"
            );
        }

        // Arm the confirmation watch BEFORE the keystroke: the target's text-changed
        // fires while the paste chord is being processed, so a subscription made in the restore
        // step (after the paste) misses it every time and waits out the full timeout.
        var pasteWatch = _pasteConfirmation?.BeginWatch(text, request.TargetProcessName);

        // Until the watch is handed to RestorePreviousClipboardAsync (which owns its disposal),
        // any throw from the paste/enter path must still release the AT-SPI subscription.
        var watchHandedOff = false;
        try
        {
            if (!await TrySendPasteAsync(
                    targetIsTerminal, request.TargetStillFocused, request.LockedFocusTarget, targetWindowId))
            {
                // ReSharper disable once SwitchStatementMissingSomeEnumCasesNoDefault -- a platform's specific reason stays as it is.
                switch (LastFailureReason)
                {
                    // A target the user left keeps the dictation on the clipboard, multiline terminal text included.
                    case InsertionFailureReason.FocusFailed:
                        LogInsertionFallback($"Auto paste fell back to clipboard: focus left the target before {pasteShortcut}.");
                        return InsertionResult.CopiedToClipboard;
                    // Prefer the platform's diagnostic (e.g. "compositor unsupported")
                    // over the generic retries-exhausted reason.
                    case InsertionFailureReason.None:
                        LastFailureReason = InsertionFailureReason.PasteRetriesExhausted;
                        break;
                }

                LogInsertionFallback(LastFailureReason == InsertionFailureReason.LockedFieldUnavailable
                    ? "Auto paste fell back to clipboard: the locked field lost focus before the paste."
                    : $"Auto paste fell back to clipboard: {pasteShortcut} could not be sent after retries.");
                return requiresSafeTerminalPaste
                    ? await HandleTerminalMultilinePasteFailureAsync(
                        text,
                        previousClipboard,
                        previousClipboardHasNonTextFormats
                    )
                    : InsertionResult.CopiedToClipboard;
            }

            bool? deliveryConfirmed = null;
            if (autoEnter)
            {
                // GTK and Wayland targets read the clipboard asynchronously after Ctrl+V; Enter
                // must not overtake that read and submit an empty or stale field. The gate result
                // is passed to restore so it does not start a second full timeout.
                var stopwatch = s_pasteDiagEnabled ? Stopwatch.StartNew() : null;
                // An app that never confirmed a paste probably can't, so Enter gets only the floor delay there.
                var shortWait = pasteWatch is { TargetHasConfirmed: false };
                deliveryConfirmed = shortWait
                    ? await pasteWatch!.WaitAsync(PasteFloorDelay, CancellationToken.None) == true
                    : await AwaitPasteDeliveryAsync(pasteWatch);
                PasteDiag(
                    $"enter gate: {(deliveryConfirmed.Value ? "confirmed" : "floor")} after {stopwatch?.ElapsedMilliseconds ?? 0} ms"
                );

                if (!await CanSendEnterAsync(request.LockedFocusTarget, targetWindowId, request.TargetStillFocused))
                {
                    LogInsertionFallback($"Auto paste sent {pasteShortcut}, but Enter was skipped: focus left the target.");
                }
                else if (!await _platform.SendEnterAsync())
                {
                    LogInsertionFallback(
                        $"Auto paste sent {pasteShortcut}, but Enter could not be sent."
                    );
                }

                if (shortWait && deliveryConfirmed is false)
                {
                    // The restore still gets the full time, so a slow app doesn't paste the old clipboard.
                    // The watch can't end this wait: Enter changes the text too, and the field may already
                    // have held the same words.
                    await _platform.DelayAsync(s_pasteConfirmTimeout);
                }
            }

            // Awaited inline (not fire-and-forget) so rapid consecutive dictations stay
            // serialized: the next insertion's clipboard snapshot must not race this restore.
            watchHandedOff = true;
            await RestorePreviousClipboardAsync(
                text,
                previousClipboard,
                previousClipboardHasNonTextFormats,
                previousRichFormats,
                pasteWatch,
                deliveryConfirmed
            );
            return InsertionResult.Pasted;
        }
        finally
        {
            if (!watchHandedOff)
            {
                pasteWatch?.Dispose();
            }
        }
    }

    /// <summary>
    ///     Reads clipboard reference text after the caller has obtained consent. The session
    ///     must remain input-eligible, and an active insertion must not supply its temporary text.
    /// </summary>
    public async Task<string?> TryGetClipboardTextAsync(
        int maxChars = int.MaxValue,
        CancellationToken ct = default
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxChars);
        ct.ThrowIfCancellationRequested();
        if (!_inputAllowed() || !await _insertionGate.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            if (!_inputAllowed())
            {
                return null;
            }

            var text = await _platform.TryGetClipboardTextAsync(maxChars, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return _inputAllowed() ? text : null;
        }
        finally
        {
            _insertionGate.Release();
        }
    }

    /// <summary>
    ///     Types a chunk of streamed text directly via the platform typing backend — no clipboard,
    ///     no per-chunk focus delay — for streaming a spoken-command result onto the page. The caller
    ///     ensures the target holds focus. Terminal multiline chunks are rejected defensively; the
    ///     orchestrator normally keeps recognized terminals out of streaming entirely so their
    ///     completed result can use the content-aware one-shot policy. <paramref name="throwIfCanceled" />
    ///     runs before each typing operation, never in the middle of one.
    /// </summary>
    public async Task<(bool Succeeded, bool DeliveredPartialText)> TypeStreamChunkAsync(
        string text,
        string? targetProcessName = null,
        Action? throwIfCanceled = null
    )
    {
        if (text.Length > _platform.MaxDirectTypingLength
            || (IsTerminalApp(targetProcessName) && ContainsLineBreak(text)))
        {
            return (false, false);
        }

        throwIfCanceled?.Invoke();
        var ok = await _platform.TypeTextAsync(text, unicodeBackendsOnly: !IsAsciiSafe(text), throwIfCanceled);
        return (ok, !ok && _platform.LastTypingDeliveredPartialText);
    }

    /// <summary>
    ///     Best-effort re-activates the captured target window before a streaming insertion types
    ///     into it, so output lands in the window the command was issued from rather than whatever
    ///     holds focus after the LLM round-trip. Mirrors the focus step <see cref="InsertTextAsync(TextInsertionRequest)" />
    ///     performs; returns false when the target could not be confirmed focused.
    /// </summary>
    public Task<bool> FocusWindowAsync(string? targetWindowId)
    {
        return FocusTargetWindowAsync(targetWindowId);
    }

    /// <summary>True when every typing backend the platform may use can type non-ASCII text.</summary>
    public bool CanTypeNonAscii => _platform.CanTypeNonAscii;

    /// <summary>
    ///     Whether the Auto insertion policy would deliver to this target by direct typing based on
    ///     the app alone (terminals, supported browsers, Codex windows) — independent of text content.
    ///     Lets a streaming caller decide whether typing each chunk matches what the one-shot insert
    ///     would do, or whether it must defer to the content-aware one-shot path (clipboard paste for
    ///     GUI targets, ASCII-safety for unknown ones). Because a stream's eventual newline content is
    ///     unknown, streaming callers must additionally exclude terminal processes.
    /// </summary>
    public static bool AppPrefersDirectTyping(string? processName, string? windowTitle)
    {
        return ShouldTypeDirectly(processName, windowTitle);
    }

    // A single synthesized Ctrl+C can be dropped by the compositor or the app; retry a few times.
    private const int CopyProbeAttempts = 3;

    public async Task<string> CaptureSelectedTextAsync(
        bool targetIsTerminal = false, CancellationToken cancellation = default)
    {
        // No PRIMARY-selection fallback: after an edit types over the selection PRIMARY holds a stale
        // leftover, so a failed copy probe means empty. targetIsTerminal switches the probe to
        // Ctrl+Shift+C — a plain Ctrl+C in a terminal is SIGINT, not copy, so it captures nothing and
        // would interrupt whatever is running there.
        // Not queued behind another insertion: the caller's focus snapshot (and with it
        // the terminal-safe copy chord) would be stale by the time the probe ran.
        if (!await _insertionGate.WaitAsync(0, CancellationToken.None))
        {
            LogInsertionFallback("Selection capture skipped: another insertion is in progress.");
            return "";
        }

        string captured;
        try
        {
            captured = await ProbeSelectionViaCopyAsync(targetIsTerminal, cancellation);
        }
        finally
        {
            _insertionGate.Release();
        }

        return string.IsNullOrWhiteSpace(captured) ? "" : captured;
    }

    private async Task<string> ProbeSelectionViaCopyAsync(bool targetIsTerminal, CancellationToken cancellation)
    {
        var previousClipboard = await _platform.TryGetClipboardTextAsync();
        var previousClipboardHasNonTextFormats =
            await _platform.ClipboardHasNonTextFormatsAsync();

        if (cancellation.IsCancellationRequested)
        {
            return "";
        }

        // Only prime a sentinel when the clipboard already holds text we can detect against and
        // restore: a null read means it's empty or non-text (an image / file list) we must not
        // clobber. Skipping it there is safe — a no-op copy leaves the read empty anyway. The
        // sentinel only earns its keep against stale text, which a copy with no selection would
        // otherwise leave intact and misread.
        var useSentinel = previousClipboard is not null;
        var sentinel = $"⁣TW-SEL-PROBE-{Guid.NewGuid():N}";
        if (useSentinel)
        {
            await _platform.SetClipboardTextAsync(sentinel);
        }

        var afterCopy = "";
        for (var attempt = 1; attempt <= CopyProbeAttempts; attempt++)
        {
            if (!await _platform.SendCopyAsync(targetIsTerminal, cancellation))
            {
                // Canceled, or no usable injection backend — retrying won't help.
                break;
            }

            await _platform.DelayAsync(TimeSpan.FromMilliseconds(150));
            afterCopy = await _platform.TryGetClipboardTextAsync() ?? "";

            // With a sentinel, a real selection copied when the clipboard diverges from it.
            // Without one, any non-empty read is the selection.
            var gotSelection = useSentinel
                ? !string.Equals(afterCopy, sentinel, StringComparison.Ordinal)
                : afterCopy.Length > 0;
            if (gotSelection)
            {
                break;
            }
        }

        if (!useSentinel)
        {
            if (previousClipboardHasNonTextFormats)
            {
                LogInsertionFallback(ClipboardNonTextCouldNotRestoreMessage);
            }

            return afterCopy;
        }

        if (previousClipboardHasNonTextFormats)
        {
            LogInsertionFallback(ClipboardRichRestoreLossyMessage);
        }

        await _platform.SetClipboardTextAsync(previousClipboard!);
        return string.Equals(afterCopy, sentinel, StringComparison.Ordinal) ? "" : afterCopy;
    }

    // Once the user has left, a later check that can't read the window must not let the insertion go on.
    private static Func<Task<bool>>? LatchOnceLeft(Func<Task<bool>>? targetStillFocused)
    {
        if (targetStillFocused is null)
        {
            return null;
        }

        var left = false;
        return async () =>
        {
            left = left || !await targetStillFocused();
            return !left;
        };
    }

    private static async Task<bool> IsStillTargetedAsync(Func<Task<bool>>? targetStillFocused)
    {
        return targetStillFocused is null || await targetStillFocused();
    }

    private async Task<bool> FocusTargetWindowAsync(string? targetWindowId)
    {
        var activeWindowId = _platform.GetActiveWindowId();
        if (string.IsNullOrWhiteSpace(targetWindowId) || activeWindowId == targetWindowId)
        {
            await _platform.DelayAsync(s_focusDelay);
            return true;
        }

        // Activating a predecessor's target while another session is recording would corrupt that
        // session's window snapshot/profile match (PA4). A null active id means Wayland without
        // xdotool, where activation is a no-op — suppressing there would only degrade benign
        // insertions. Residual: the predicate reads false for a session that is STARTING, and the
        // whole start cue (prior-speech stop, start sound/TTS) runs before capture opens, so an
        // activation landing in that interval is missed; closing it needs a shared focus/start
        // arbiter, deliberately out of scope.
        if (activeWindowId is not null && _isRecording())
        {
            Trace.WriteLine(
                $"Suppressed focus activation for target window '{targetWindowId}' because another session is recording."
            );
            return false;
        }

        var focusRequested = await _platform.ActivateWindowAsync(targetWindowId);
        await _platform.DelayAsync(s_focusDelay);
        return focusRequested || _platform.GetActiveWindowId() == targetWindowId;
    }

    /// <summary>
    ///     Confirms the clipboard actually serves <paramref name="expected" /> before we
    ///     send the paste chord, with one clipboard re-set + re-verify when the first pass fails
    ///     (wl-copy occasionally dies before its serving child takes over the selection).
    /// </summary>
    private async Task<bool> VerifyClipboardServesAsync(string expected)
    {
        if (await WaitForClipboardToServeAsync(expected))
        {
            return true;
        }

        PasteDiag("clipboard verify exhausted; re-setting clipboard once");
        return await _platform.SetClipboardTextAsync(expected)
               && await WaitForClipboardToServeAsync(expected);
    }

    private async Task<bool> WaitForClipboardToServeAsync(string expected)
    {
        for (var attempt = 0; attempt < ClipboardVerifyAttempts; attempt++)
        {
            if (attempt > 0)
            {
                await _platform.DelayAsync(s_clipboardVerifyRetryDelay);
            }

            // wl-paste may append a trailing newline the write never had — compare
            // content modulo that, matching the ownership check in the restore below.
            var read = await _platform.TryGetClipboardTextAsync();
            if (
                read is null
                || !string.Equals(
                    read.TrimEnd('\n'),
                    expected.TrimEnd('\n'),
                    StringComparison.Ordinal
                )
            )
            {
                continue;
            }

            PasteDiag($"clipboard verified serving on attempt {attempt + 1}");
            return true;
        }

        PasteDiag($"clipboard verify failed after {ClipboardVerifyAttempts} attempts");
        return false;
    }

    /// <summary>
    ///     Failure exit for terminal multiline auto-paste. The clipboard already holds our
    ///     staged text but no keystroke was sent, so — unlike the paste path — there is no
    ///     in-flight transfer to protect. Restore a faithfully captured plain-text predecessor;
    ///     otherwise retain the staged text as a manual-paste fallback. Ownership-checked like
    ///     the post-paste restore: if the user copied something newer while the insert was
    ///     failing, leave their copy alone rather than clobbering it with the stale snapshot.
    ///     The result classifies the FINAL clipboard state:
    ///     <see cref="InsertionResult.CopiedToClipboard" /> when the staged text is still
    ///     reliably on the clipboard for the user to paste by hand,
    ///     <see cref="InsertionResult.Failed" /> when it is not.
    /// </summary>
    private async Task<InsertionResult> HandleTerminalMultilinePasteFailureAsync(
        string stagedText,
        string? previousClipboard,
        bool previousClipboardHasNonTextFormats
    )
    {
        // First read after the staging write — the widest wl-paste lag window there is, so use
        // the same retrying read as the pre-paste verify rather than a single shot that would
        // mistake a lagged read for the user having copied something newer.
        if (!await WaitForClipboardToServeAsync(stagedText))
        {
            return InsertionResult.Failed;
        }

        if (previousClipboard is null || previousClipboardHasNonTextFormats)
        {
            if (previousClipboardHasNonTextFormats)
            {
                LogInsertionFallback(
                    previousClipboard is null
                        ? ClipboardNonTextCouldNotRestoreMessage
                        : ClipboardRichRestoreSkippedMessage
                );
            }

            return InsertionResult.CopiedToClipboard;
        }

        try
        {
            if (await _platform.SetClipboardTextAsync(previousClipboard))
            {
                // A predecessor equal to what we staged leaves our text on the clipboard,
                // so the restore succeeding is still a clipboard delivery.
                return string.Equals(
                    previousClipboard.TrimEnd('\n'),
                    stagedText.TrimEnd('\n'),
                    StringComparison.Ordinal
                )
                    ? InsertionResult.CopiedToClipboard
                    : InsertionResult.Failed;
            }
        }
        catch
        {
            /* verify the final clipboard state below */
        }

        // Single-shot on purpose, unlike the wait above: the restore write already ran and
        // returned (or threw), so there is no in-flight backend left to catch up with —
        // retrying here would just wait around for the staged text to reappear and could
        // report a delivery over what is actually a lost restore.
        try
        {
            var current = await _platform.TryGetClipboardTextAsync();
            return current is not null
                   && string.Equals(
                       current.TrimEnd('\n'),
                       stagedText.TrimEnd('\n'),
                       StringComparison.Ordinal
                   )
                ? InsertionResult.CopiedToClipboard
                : InsertionResult.Failed;
        }
        catch
        {
            return InsertionResult.Failed;
        }
    }

    private async Task RestorePreviousClipboardAsync(
        string pastedText,
        string? previousClipboard,
        bool previousClipboardHasNonTextFormats,
        IReadOnlyList<ClipboardFormatData>? previousRichFormats,
        IPasteWatch? watch,
        bool? deliveryConfirmed
    )
    {
        if (previousClipboard is null && previousRichFormats is not { Count: > 0 })
        {
            if (previousClipboardHasNonTextFormats && _preserveClipboard())
            {
                LogInsertionFallback(ClipboardNonTextCouldNotRestoreMessage);
            }

            // Nothing to restore — no restore write can cut off the in-flight paste,
            // so there is nothing to wait for either. Still drop the watch armed
            // before the paste chord: its event subscription must not outlive the insertion.
            watch?.Dispose();
            return;
        }

        using (watch)
        {
            // Event-driven gate: a positive "text landed" signal means the target has read
            // the clipboard, so restoring now cannot cut off the transfer. The watch was
            // armed before the keystroke, so a text-changed that already fired is latched
            // and confirms instantly. Indeterminate (no watch — confirmer absent or AT-SPI
            // idle — or no event within the window) falls back to the fixed floor delay
            // that previously bounded this race on its own. Auto-enter has already paid this
            // gate before sending Enter, so reuse its result instead of re-arming a fresh timeout.
            if (deliveryConfirmed is null)
            {
                var stopwatch = s_pasteDiagEnabled ? Stopwatch.StartNew() : null;
                deliveryConfirmed = await AwaitPasteDeliveryAsync(watch);
                PasteDiag(
                    $"restore gate: {(deliveryConfirmed.Value ? "confirmed" : "floor")} after {stopwatch?.ElapsedMilliseconds ?? 0} ms"
                );
            }
            else
            {
                PasteDiag(
                    $"restore gate: {(deliveryConfirmed.Value ? "confirmed" : "floor")} reused from enter gate"
                );
            }

            // Read after the gate so a toggle flipped while the paste was in flight still decides.
            if (!_preserveClipboard())
            {
                PasteDiag("restore skipped: Preserve clipboard content is off");
                return;
            }

            if (!await ClipboardStillHoldsPastedTextAsync())
            {
                return;
            }

            if (previousClipboardHasNonTextFormats)
            {
                if (previousRichFormats is not { Count: > 0 })
                {
                    LogInsertionFallback(ClipboardRichRestoreSkippedMessage);
                    return;
                }

                // Our staged copy offers only text, so anything else may be a newer copy.
                switch (await _platform.ClipboardOffersOnlyTextAsync())
                {
                    case null:
                        LogInsertionFallback(ClipboardFormatsUnknownRestoreSkippedMessage);
                        return;
                    case false:
                        return;
                }

                // ReSharper disable once SwitchStatementMissingSomeEnumCasesNoDefault -- Restored and Superseded need no message.
                switch (await _platform.TryRestoreRichClipboardAsync(
                            previousClipboard,
                            previousRichFormats,
                            StagedTextStillOwnsClipboardAsync
                        ))
                {
                    case RichClipboardRestoreResult.OwnershipUnknown:
                        LogInsertionFallback(ClipboardFormatsUnknownRestoreSkippedMessage);
                        break;
                    case RichClipboardRestoreResult.Failed:
                        LogInsertionFallback(ClipboardRichRestoreFailedMessage);
                        break;
                }

                return;
            }

            try
            {
                if (previousClipboard is not null)
                {
                    await _platform.SetClipboardTextAsync(previousClipboard);
                }
            }
            catch
            {
                /* best effort restore */
            }
        }

        return;

        // Ownership check: only restore when the clipboard still holds OUR text —
        // content equality, not identity, since Wayland re-serves can differ by a
        // trailing newline. If another app replaced it meanwhile, restoring would
        // clobber the user's newer copy.
        async Task<bool> ClipboardStillHoldsPastedTextAsync()
        {
            var current = await _platform.TryGetClipboardTextAsync();
            // ReSharper disable once InvertIf -- early-return guard clause; inverting would nest the happy path
            if (current is null)
            {
                // Null is not proof the clipboard is still ours: another app may have replaced
                // it with content serving no plain text (an image, a file list), or the read
                // timed out. Unproven ownership is not permission to overwrite.
                LogInsertionFallback(ClipboardUnprovableRestoreSkippedMessage);
                return false;
            }

            return string.Equals(
                current.TrimEnd('\n'),
                pastedText.TrimEnd('\n'),
                StringComparison.Ordinal
            );
        }

        // Matching text is not enough for the rich restore: a rich copy of the dictated text adds
        // formats our staged copy never offered.
        async Task<bool?> StagedTextStillOwnsClipboardAsync() =>
            await ClipboardStillHoldsPastedTextAsync() ? await _platform.ClipboardOffersOnlyTextAsync() : false;
    }

    private async Task<bool> AwaitPasteDeliveryAsync(IPasteWatch? watch)
    {
        var confirmed =
            watch is not null
            && await watch.WaitAsync(s_pasteConfirmTimeout, CancellationToken.None) == true;
        if (!confirmed)
        {
            await _platform.DelayAsync(PasteFloorDelay);
        }

        return confirmed;
    }

    private TimeSpan PasteFloorDelay =>
        _platform.IsKdePlasma ? s_clipboardRestoreDelayKde : s_clipboardRestoreDelayDefault;

    private async Task<bool> TrySendPasteAsync(
        bool useTerminalShortcut,
        Func<Task<bool>>? targetStillFocused,
        LockedFocusTarget? lockedTarget,
        string? targetWindowId)
    {
        for (var attempt = 1; attempt <= PasteAttemptCount; attempt++)
        {
            if (attempt > 1)
            {
                await _platform.DelayAsync(s_pasteRetryDelay);
            }

            // Beginning the confirmation watch can also observe a newer focus event.
            if ((attempt > 1 && !await CanContinueInputAsync(lockedTarget, targetWindowId))
                || (lockedTarget?.Element is { } field && _learningConsent() && !IsTrackedFocus(field)))
            {
                LastFailureReason = InsertionFailureReason.LockedFieldUnavailable;
                return false;
            }

            if (await _platform.SendPasteAsync(useTerminalShortcut, () => IsStillTargetedAsync(targetStillFocused)))
            {
                return true;
            }

            // Asked again because the new window itself can make the platform skip its backends.
            if (!await IsStillTargetedAsync(targetStillFocused))
            {
                LastFailureReason = InsertionFailureReason.FocusFailed;
                return false;
            }

            // If the platform identified a structural reason on the
            // first attempt (compositor unsupported, socket missing),
            // retrying won't help — let the caller's reason-aware popup
            // take over immediately.
            var platformReason = _platform.LastFailureReason;
            if (
                platformReason
                is not (InsertionFailureReason.WtypeCompositorUnsupported
                or InsertionFailureReason.YdotoolSocketUnreachable
                or InsertionFailureReason.NoWaylandTypingTool
                or InsertionFailureReason.WtypeXWaylandTarget
                or InsertionFailureReason.WtypeGtk3PasteTarget
                or InsertionFailureReason.WtypeTargetUnverified
                or InsertionFailureReason.SessionLocked)
            )
            {
                continue;
            }

            // First-failing structural reason within this request wins — a later,
            // more generic reason from this fallback's own chain walk must not
            // downgrade an earlier specific one (e.g. "ydotool socket unreachable"
            // is a more useful hint than the generic "no typing tool").
            if (LastFailureReason == InsertionFailureReason.None)
            {
                LastFailureReason = platformReason;
            }

            return false;
        }

        return false;
    }

    private async Task<InsertionResult> CopyInsteadOfTypingAsync(string text, Action? onDelivering)
    {
        if (!_platform.IsClipboardSetAvailable)
            return InsertionResult.MissingClipboardTool;

        onDelivering?.Invoke();
        return await _platform.SetClipboardTextAsync(text)
            ? InsertionResult.CopiedToClipboard
            : InsertionResult.Failed;
    }

    private async Task<InsertionResult> TypeTextAsync(
        string text,
        string? targetWindowId,
        bool autoEnter,
        LockedFocusTarget? lockedTarget,
        bool unicodeBackendsOnly = false,
        Func<Task<bool>>? targetStillFocused = null,
        Action? onDelivering = null
    )
    {
        if (!await FocusTargetWindowAsync(targetWindowId))
        {
            LastFailureReason = InsertionFailureReason.FocusFailed;
            LogInsertionFallback("Direct typing fell back: target window could not be focused.");
            return InsertionResult.Failed;
        }

        if (lockedTarget is not null && await RestoreLockedFocusAsync(lockedTarget, targetWindowId) is false)
        {
            LastFailureReason = InsertionFailureReason.LockedFieldUnavailable;
            LogInsertionFallback(
                "Auto paste fell back to clipboard: the field focused at recording start could not be restored."
            );
            return await CopyInsteadOfTypingAsync(text, onDelivering);
        }

        Task<bool>? check = null;
        var checkWhileTyping = false;
        var typed = 0;
        while (typed < text.Length)
        {
            // A held modifier is a shortcut in progress, such as Alt+Tab. xdotool would release it and press it
            // again after the piece, breaking the shortcut and leaving the key down if the user let go meanwhile.
            for (var polls = 0; targetStillFocused is not null && _platform.IsModifierHeld; polls++)
            {
                if (polls == MaxModifierPolls)
                {
                    LogInsertionFallback("Direct typing fell back to clipboard: a modifier key stayed held.");
                    return await CopyUntypedTextAsync(text, typed, onDelivering);
                }

                await _platform.DelayAsync(s_modifierPollDelay);
            }

            check ??= IsStillTargetedAsync(targetStillFocused);
            if (typed == 0)
            {
                // xdotool answers at once. A compositor query can take as long as a piece, so later ones run while it's typed.
                checkWhileTyping = !check.IsCompleted;
            }

            if (!await check)
            {
                LastFailureReason = InsertionFailureReason.FocusFailed;
                LogInsertionFallback("Direct typing fell back to clipboard: focus left the target.");
                return await CopyUntypedTextAsync(text, typed, onDelivering);
            }

            var end = targetStillFocused is null ? text.Length : TypingPieceEnd(text, typed);
            check = checkWhileTyping && end < text.Length ? IsStillTargetedAsync(targetStillFocused) : null;
            if (!await _platform.TypeTextAsync(text[typed..end], unicodeBackendsOnly, onDelivering))
            {
                var delivered = _platform.LastTypingDeliveredPartialText;
                var focusLeft = (check is not null && !await check) || !await IsStillTargetedAsync(targetStillFocused);
                if (focusLeft)
                {
                    LastFailureReason = InsertionFailureReason.FocusFailed;
                }
                else if (_platform.LastFailureReason != InsertionFailureReason.None)
                {
                    LastFailureReason = _platform.LastFailureReason;
                }

                LogInsertionFallback("Direct typing failed.");
                // A failed piece may already have delivered a prefix of unknown length.
                // Only copy the suffix when we know exactly where typing stopped.
                LastTypingDeliveredPartialText = delivered;
                return !delivered && (typed > 0 || focusLeft)
                    ? await CopyUntypedTextAsync(text, typed, onDelivering)
                    : InsertionResult.Failed;
            }

            typed = end;
        }

        if (!autoEnter)
        {
            return InsertionResult.Typed;
        }

        if (!await CanSendEnterAsync(lockedTarget, targetWindowId, targetStillFocused))
        {
            LogInsertionFallback("Direct typing succeeded, but Enter was skipped: focus left the target.");
        }
        else if (!await _platform.SendEnterAsync())
        {
            LogInsertionFallback("Direct typing succeeded, but Enter could not be sent.");
        }

        return InsertionResult.Typed;
    }

    // Only the rest, so that pasting it after the part already typed completes the dictation.
    private async Task<InsertionResult> CopyUntypedTextAsync(string text, int typed, Action? onDelivering)
    {
        LastTypingDeliveredPartialText = typed > 0;
        if (!_platform.IsClipboardSetAvailable)
        {
            return InsertionResult.MissingClipboardTool;
        }

        onDelivering?.Invoke();
        return await _platform.SetClipboardTextAsync(text[typed..])
            ? InsertionResult.CopiedToClipboard
            : InsertionResult.Failed;
    }

    // Keeps CRLF (one line break) and surrogate pairs (one character) in one piece.
    private static int TypingPieceEnd(string text, int start)
    {
        var end = Math.Min(start + TypingPieceLength, text.Length);
        return end < text.Length
               && ((text[end - 1] == '\r' && text[end] == '\n') || char.IsSurrogatePair(text[end - 1], text[end]))
            ? end + 1
            : end;
    }

    private async Task<InsertionResult> SendEnterOnlyAsync(
        string? targetWindowId,
        LockedFocusTarget? lockedTarget,
        Func<Task<bool>>? targetStillFocused
    )
    {
        if (!_platform.IsPasteAvailable)
        {
            return InsertionResult.MissingPasteTool;
        }

        if (!await FocusTargetWindowAsync(targetWindowId))
        {
            LogInsertionFallback("Enter command failed: target window could not be focused.");
            return InsertionResult.ActionFailed;
        }

        if (lockedTarget is null || await RestoreLockedFocusAsync(lockedTarget, targetWindowId) is not false)
        {
            if (await IsStillTargetedAsync(targetStillFocused))
            {
                return await _platform.SendEnterAsync()
                    ? InsertionResult.ActionHandled
                    : InsertionResult.ActionFailed;
            }

            LogInsertionFallback("Enter command failed: focus left the target.");
            return InsertionResult.ActionFailed;
        }

        LastFailureReason = InsertionFailureReason.LockedFieldUnavailable;
        LogInsertionFallback("Enter command skipped: the field focused at recording start could not be restored.");
        return InsertionResult.NoText;
    }

    private static bool ShouldTypeDirectly(string? processName, string? windowTitle)
    {
        return ContainsCodex(processName)
               || ContainsCodex(windowTitle)
               || ShouldTypeBrowserDirectly(processName, windowTitle)
               || IsTerminalApp(processName);

        static bool ContainsCodex(string? value)
        {
            return !string.IsNullOrWhiteSpace(value)
                   && value.Contains("codex", StringComparison.OrdinalIgnoreCase);
        }

        static bool ShouldTypeBrowserDirectly(string? processName, string? title)
        {
            return ActiveWindowService.IsSupportedBrowserWindow(processName, title)
                   && !IsMailBrowserWindow(title);
        }

        static bool IsMailBrowserWindow(string? title)
        {
            return !string.IsNullOrWhiteSpace(title)
                   && (
                       title.Contains(" Mail", StringComparison.OrdinalIgnoreCase)
                       || title.Contains("Gmail", StringComparison.OrdinalIgnoreCase)
                   );
        }
    }

    /// <summary>
    ///     Whether the target process is a terminal emulator. Terminals bind Ctrl+V to
    ///     readline quoted-insert (not paste) and map plain Ctrl+C to SIGINT (copy is
    ///     Ctrl+Shift+C), so both text insertion and selection-capture must be
    ///     terminal-aware. Substring match on "terminal" (not suffix) is intentional:
    ///     GNOME/MATE use a client-server model so the process is "gnome-terminal-server",
    ///     and Linux truncates /proc/pid/comm to 15 bytes, yielding "gnome-terminal-" —
    ///     contains "terminal" but doesn't end with it. The trailing `EndsWith("term")`
    ///     catches xfce4-terminal etc.
    /// </summary>
    public static bool IsXterm(string? processName)
    {
        return ProcessNameNormalizer.Normalize(processName)
            .Equals("xterm", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsTerminalApp(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return false;
        }

        var process = ProcessNameNormalizer.Normalize(processName);
        if (
            process.Equals("kitty", StringComparison.OrdinalIgnoreCase)
            || process.Equals("gnome-terminal", StringComparison.OrdinalIgnoreCase)
            || process.Equals("konsole", StringComparison.OrdinalIgnoreCase)
            || process.Equals("alacritty", StringComparison.OrdinalIgnoreCase)
            || process.Equals("wezterm", StringComparison.OrdinalIgnoreCase)
            || process.Equals("xterm", StringComparison.OrdinalIgnoreCase)
            || process.Equals("tilix", StringComparison.OrdinalIgnoreCase)
            || process.Equals("ghostty", StringComparison.OrdinalIgnoreCase)
            || process.Equals("foot", StringComparison.OrdinalIgnoreCase)
            || process.Equals("ptyxis", StringComparison.OrdinalIgnoreCase)
            || process.Equals("terminator", StringComparison.OrdinalIgnoreCase)
            || process.Equals("warp", StringComparison.OrdinalIgnoreCase)
            || process.Equals("hyper", StringComparison.OrdinalIgnoreCase)
            || process.Equals("st", StringComparison.OrdinalIgnoreCase)
            || process.Equals("urxvt", StringComparison.OrdinalIgnoreCase)
            || process.Equals("rxvt", StringComparison.OrdinalIgnoreCase)
        )
        {
            return true;
        }

        return process.Contains("terminal", StringComparison.OrdinalIgnoreCase)
               || process.EndsWith("term", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     True when the text is safe for ydotool's layout-dependent <c>type</c>.
    ///     Tab, newline, and printable ASCII (0x20–0x7E) are synthesizable without
    ///     a layout lookup; anything outside that range may render as the wrong glyph
    ///     on non-US keyboards and is routed through clipboard paste instead.
    /// </summary>
    private static bool IsAsciiSafe(string text)
    {
        // ReSharper disable once ForeachCanBeConvertedToQueryUsingAnotherGetEnumerator -- explicit char scan avoids the LINQ enumerator allocation on the text-insertion path
        foreach (var c in text)
        {
            if (c is '\t' or '\n' or '\r')
            {
                continue;
            }

            if (c < 0x20 || c > 0x7E)
            {
                return false;
            }
        }

        return true;
    }

    private static bool ContainsLineBreak(string text)
    {
        return text.AsSpan().IndexOfAny('\r', '\n') >= 0;
    }

    /// <summary>
    ///     Env-gated (TW_PASTE_DIAG=1) per-paste diagnostic trace. Off by default so the
    ///     hot path stays silent; used to validate the paste-readiness fix in the field.
    /// </summary>
    private static void PasteDiag(string message)
    {
        if (s_pasteDiagEnabled)
        {
            Trace.WriteLine($"[PasteDiag] {message}");
        }
    }

    private void LogInsertionFallback(string message)
    {
        Trace.WriteLine($"[TextInsertionService] {message}");
        try
        {
            _errorLog?.AddEntry(message, ErrorCategory.Insertion);
        }
        catch
        {
            // Diagnostics must never block dictation output.
        }
    }
}

internal interface ITextInsertionPlatform
{
    bool IsClipboardSetAvailable { get; }
    bool IsPasteAvailable { get; }
    bool IsKdePlasma { get; }
    int MaxDirectTypingLength => int.MaxValue;

    /// <summary>True while the user holds a modifier key, where the platform can tell.</summary>
    bool IsModifierHeld => false;

    /// <summary>
    ///     True when the platform should default to direct typing for any
    ///     target it cannot identify. On Wayland-without-xdotool we have no
    ///     reliable active-window detection, so <c>targetProcessName</c> is
    ///     almost always null; the paste path then sends a Ctrl+V that
    ///     terminals reject (readline quoted-insert), Claude Code interprets
    ///     as image paste, vim sees as normal-mode garbage, etc. Direct
    ///     typing via ydotool works in all of those.
    /// </summary>
    bool PrefersDirectTypingForUnknownTarget { get; }

    /// <summary>True when the platform has a typing backend that can type non-ASCII text.</summary>
    bool CanTypeNonAscii => true;

    /// <summary>True when the chain has a backend that Unicode-only typing skips.</summary>
    bool HasAsciiOnlyTypingBackend => false;

    InsertionFailureReason LastFailureReason { get; }

    /// <summary>
    ///     True when some text may have reached the target before typing failed,
    ///     even if the first process timed out. The caller must then suppress the
    ///     clipboard fallback — a full re-paste would duplicate the delivered prefix —
    ///     regardless of which failure reason was recorded.
    /// </summary>
    bool LastTypingDeliveredPartialText { get; }

    Task<string?> TryGetClipboardTextAsync() =>
        TryGetClipboardTextAsync(int.MaxValue, CancellationToken.None);

    /// <summary>Older platforms do not expose opt-in reference reads.</summary>
    Task<string?> TryGetClipboardTextAsync(int maxChars, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<string?>(null);
    }
    Task<bool> SetClipboardTextAsync(string text);

    /// <summary>
    ///     True when the clipboard currently offers a MIME type beyond ordinary plain text
    ///     (an image, a file list, HTML, etc.) — queried before an insertion overwrites the
    ///     clipboard, so a caller can tell whether the value it is about to destroy was
    ///     something a plain-text round trip cannot faithfully preserve or restore.
    /// </summary>
    Task<bool> ClipboardHasNonTextFormatsAsync();

    /// <summary>
    ///     True when the format listing showed nothing but text, false when it showed another
    ///     format, null when the listing failed or timed out.
    /// </summary>
    async Task<bool?> ClipboardOffersOnlyTextAsync() => !await ClipboardHasNonTextFormatsAsync();

    /// <summary>
    ///     Reads the clipboard's formats (e.g. <c>text/html</c>) as raw bytes so they can be put
    ///     back after an insertion: the non-text ones on X11, every listed one on Wayland.
    ///     Null when the platform cannot capture them.
    /// </summary>
    Task<IReadOnlyList<ClipboardFormatData>?> TryCaptureRichClipboardAsync() =>
        Task.FromResult<IReadOnlyList<ClipboardFormatData>?>(null);

    /// <summary>
    ///     Owns the clipboard with every captured format and any original plain text. Where the
    ///     write needs setup first (Wayland), <paramref name="stillOwnsClipboard" /> is asked again
    ///     right before it (null: unknown); a newer copy is left alone.
    /// </summary>
    Task<RichClipboardRestoreResult> TryRestoreRichClipboardAsync(
        string? text,
        IReadOnlyList<ClipboardFormatData> formats,
        Func<Task<bool?>> stillOwnsClipboard
    ) =>
        Task.FromResult(RichClipboardRestoreResult.Failed);

    Task DelayAsync(TimeSpan delay);
    string? GetActiveWindowId();
    Task<bool> ActivateWindowAsync(string windowId);

    /// <summary>
    ///     Synthesizes a paste. When <paramref name="useTerminalShortcut" /> is true,
    ///     sends Ctrl+Shift+V (terminals map plain Ctrl+V to readline quoted-insert);
    ///     otherwise Ctrl+V.
    /// </summary>
    Task<bool> SendPasteAsync(bool useTerminalShortcut = false);

    /// <summary>
    ///     Asks <paramref name="maySend" /> right before the chord, after anything that can take time, and sends
    ///     nothing when it says no.
    /// </summary>
    async Task<bool> SendPasteAsync(bool useTerminalShortcut, Func<Task<bool>> maySend) =>
        await maySend() && await SendPasteAsync(useTerminalShortcut);

    Task<bool> TypeTextAsync(string text);

    /// <summary>
    ///     Types <paramref name="text" />; when <paramref name="unicodeBackendsOnly" /> is true,
    ///     skips backends that cannot type non-ASCII text.
    /// </summary>
    Task<bool> TypeTextAsync(string text, bool unicodeBackendsOnly) => TypeTextAsync(text);

    /// <summary>
    ///     Runs <paramref name="throwIfCanceled" /> before each typing operation, so a throw leaves no key pressed.
    /// </summary>
    Task<bool> TypeTextAsync(string text, bool unicodeBackendsOnly, Action? throwIfCanceled)
    {
        throwIfCanceled?.Invoke();
        return TypeTextAsync(text, unicodeBackendsOnly);
    }

    /// <summary>
    ///     Synthesizes a copy. When <paramref name="useTerminalShortcut" /> is true,
    ///     sends Ctrl+Shift+C (terminals map plain Ctrl+C to SIGINT); otherwise Ctrl+C.
    /// </summary>
    Task<bool> SendCopyAsync(bool useTerminalShortcut);

    /// <summary>Starts no chord once <paramref name="cancellation" /> is requested, also not with the next backend.</summary>
    Task<bool> SendCopyAsync(bool useTerminalShortcut, CancellationToken cancellation) =>
        cancellation.IsCancellationRequested ? Task.FromResult(false) : SendCopyAsync(useTerminalShortcut);

    Task<bool> SendEnterAsync();
}

/// <summary>
///     Wire-level adapter that walks a per-compositor backend chain. The
///     chain is built once at construction; per-attempt failure reasons are
///     surfaced through <see cref="LastFailureReason" /> so the higher layer
///     can stop retrying when the failure is structural (compositor refused
///     wtype, ydotool socket missing) rather than transient.
/// </summary>
internal sealed class LinuxTextInsertionPlatform : ITextInsertionPlatform
{
    private static readonly TimeSpan s_clipboardOperationTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan s_clipboardFirstTryTimeout = TimeSpan.FromSeconds(1);
    private const int MaxRichClipboardBytes = 16 * 1024 * 1024;
    private static readonly TimeSpan s_injectorProcessTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan s_focusedWindowProbeTimeout = TimeSpan.FromSeconds(1);

    // X11 TARGETS listings always include protocol/negotiation targets that carry no
    // content of their own alongside the plain-text encodings. None count as non-text content.
    // wl-paste listings need the same set: Xwayland bridges an X11 owner's target names to
    // Wayland verbatim, and GTK owners advertise COMPOUND_TEXT and SAVE_TARGETS there too.
    private static readonly HashSet<string> s_protocolTargets = new(
        [
            "TARGETS",
            "MULTIPLE",
            "SAVE_TARGETS",
            "TIMESTAMP",
            // ICCCM metadata and side-effect targets that Xt/Motif-based owners routinely
            // advertise. Treating them as content would strand the clipboard on plain-text copies.
            "LENGTH",
            "DELETE",
            "INSERT_SELECTION",
            "INSERT_PROPERTY",
        ],
        StringComparer.OrdinalIgnoreCase
    );

    private static readonly HashSet<string> s_textSafeTargets = new(
        [.. s_protocolTargets, "STRING", "UTF8_STRING", "TEXT", "COMPOUND_TEXT"],
        StringComparer.OrdinalIgnoreCase
    );

    // kept injected as a DI/test seam; not consumed in-tree
    // ReSharper disable once NotAccessedField.Local
    private readonly SystemCommandAvailabilityService? _commands;
    // Toolkits that load libgtk-3 (for dialogs or theming) but match shortcuts themselves,
    // so wtype's Ctrl+V reaches them: Gecko, Chromium/Electron and Qt.
    private static readonly string[] s_ownShortcutToolkitMarkers =
        ["/libxul.so", "/icudtl.dat", "/libQt5Core.so", "/libQt6Core.so"];

    private readonly IProcessRunner _ioRunner;
    private readonly Func<bool, Task<InsertionFailureReason>> _wtypeRestriction;
    private readonly Func<bool>? _inputAllowed;
    private readonly bool _isWayland;
    private readonly Func<Task<bool>> _waylandRichRestoreAvailable;
    private readonly TimeSpan _waylandCaptureBudget = s_clipboardOperationTimeout;
    private readonly TimeProvider _waylandCaptureClock = TimeProvider.System;
    private readonly ProcessRunnerWithEnv _processRunner;

    private readonly Func<
        string,
        IReadOnlyList<string>,
        Task<(int exitCode, string stderr)>
    >? _processRunnerWithStderr;

    private List<InputBackend> _chain;
    private HashSet<InputBackend> _disabled = [];
    private bool _abortChainAfterAttempt;

    private LinuxCapabilitySnapshot _snapshot;

    public LinuxTextInsertionPlatform(
        SystemCommandAvailabilityService commands,
        IProcessRunner? processRunner = null,
        Func<bool>? inputAllowed = null
    )
        : this(commands.GetSnapshot(), processRunner ?? new ProcessRunner(), inputAllowed: inputAllowed)
    {
        _commands = commands;
        // Rebuild chain in place whenever the snapshot refreshes (e.g. after ydotool setup).
        commands.SnapshotChanged += OnSnapshotChanged;
    }

    internal LinuxTextInsertionPlatform(
        SystemCommandAvailabilityService commands,
        ProcessRunnerWithEnv processRunner,
        Func<
            string,
            IReadOnlyList<string>,
            Task<(int exitCode, string stderr)>
        >? processRunnerWithStderr
    )
        : this(commands.GetSnapshot(), processRunner, processRunnerWithStderr)
    {
        _commands = commands;
        // Rebuild chain in place whenever the snapshot refreshes (e.g. after ydotool setup).
        commands.SnapshotChanged += OnSnapshotChanged;
    }

    internal LinuxTextInsertionPlatform(
        LinuxCapabilitySnapshot snapshot,
        Func<string, IReadOnlyList<string>, Task<int>> processRunner
    )
        : this(
            snapshot,
            (file, args, _) => processRunner(file, args),
            // Tests inject the legacy single-return runner that already
            // records wtype's invocation but doesn't surface stderr.
            // Adapt it to the stderr-aware shape so the chain stays on a
            // single mocked code path — otherwise real wtype would be
            // spawned, fail, and the test would never see its argv.
            async (file, args) =>
                (await processRunner(file, args).ConfigureAwait(false), string.Empty)
        )
    {
    }

    internal LinuxTextInsertionPlatform(
        LinuxCapabilitySnapshot snapshot,
        ProcessRunnerWithEnv processRunner,
        Func<
            string,
            IReadOnlyList<string>,
            Task<(int exitCode, string stderr)>
        >? processRunnerWithStderr = null,
        Func<Task<bool>>? focusedWindowIsXWayland = null,
        Func<Task<bool>>? focusedWindowIsGtk3 = null
    )
    {
        _ioRunner = new ProcessRunner();
        _snapshot = snapshot;
        _processRunner = processRunner;
        _processRunnerWithStderr = processRunnerWithStderr;
        _wtypeRestriction = async paste =>
        {
            if (focusedWindowIsXWayland is not null && await focusedWindowIsXWayland())
                return InsertionFailureReason.WtypeXWaylandTarget;
            return paste && focusedWindowIsGtk3 is not null && await focusedWindowIsGtk3()
                ? InsertionFailureReason.WtypeGtk3PasteTarget : InsertionFailureReason.None;
        };
        _waylandRichRestoreAvailable = WaylandDataControlClipboard.IsAvailableAsync;
        _isWayland = snapshot.SessionType == "Wayland";
        _chain = BuildChain(snapshot);
    }

    internal LinuxTextInsertionPlatform(
        LinuxCapabilitySnapshot snapshot,
        IProcessRunner processRunner,
        Func<Task<bool>>? waylandRichRestoreAvailable = null,
        TimeSpan? waylandCaptureBudget = null,
        TimeProvider? waylandCaptureClock = null,
        Func<Task<uint?>>? readXInputFocus = null,
        Func<bool>? inputAllowed = null
    )
    {
        _ioRunner = processRunner;
        _inputAllowed = inputAllowed;
        _snapshot = snapshot;
        _processRunner = DefaultProcessRunnerWithEnv;
        _processRunnerWithStderr = DefaultProcessRunnerWithStderr;
        _wtypeRestriction = paste => GetWtypeRestrictionAsync(paste, readXInputFocus ?? XWaylandInputFocus.ReadAsync);
        _waylandRichRestoreAvailable = waylandRichRestoreAvailable ?? WaylandDataControlClipboard.IsAvailableAsync;
        _waylandCaptureBudget = waylandCaptureBudget ?? s_clipboardOperationTimeout;
        _waylandCaptureClock = waylandCaptureClock ?? TimeProvider.System;
        _isWayland = snapshot.SessionType == "Wayland";
        _chain = BuildChain(snapshot);
    }

    public bool IsClipboardSetAvailable =>
        UsesWaylandClipboard ? IsCommandAvailable("wl-copy") : IsCommandAvailable("xclip");

    public bool IsPasteAvailable => _chain.Count > 0;

    public bool IsKdePlasma => _snapshot.Compositor == "kde";

    public bool IsModifierHeld => !_isWayland && X11HeldModifiers.AnyHeld();

    // At 8 ms per character, 2,048 characters budget about 16 s of the
    // injector's 60 s limit. Leave headroom for a busy X server and scheduler.
    public int MaxDirectTypingLength => _isWayland ? int.MaxValue : 2048;

    // On Wayland, unknown targets must be typed (not pasted): Ctrl+V is rejected by
    // terminals (readline quoted-insert), misread by vim normal mode, and treated as
    // image-paste by Claude Code. Gate on a Wayland-native typing backend (ydotool or wtype),
    // not on xdotool's presence — xdotool can't see Wayland windows.
    public bool PrefersDirectTypingForUnknownTarget =>
        _isWayland
        && (
            _snapshot.HasYdotoolAvailable
            || _snapshot is { HasWtype: true, CompositorRejectsWtype: false }
        );

    // Only wtype (where the compositor accepts it) types Unicode reliably. ydotool types only
    // the US keymap; xdotool's per-character keycode remap is missed by some X clients (e.g.
    // existing Firefox windows, gnome-terminal), silently dropping the character.
    public bool CanTypeNonAscii =>
        !_snapshot.CompositorRejectsWtype && _chain.Contains(InputBackend.Wtype);

    public bool HasAsciiOnlyTypingBackend => _chain.Exists(IsAsciiOnly);

    private static bool IsAsciiOnly(InputBackend backend) =>
        backend is InputBackend.Xdotool or InputBackend.Ydotool;

    public InsertionFailureReason LastFailureReason { get; private set; } = InsertionFailureReason.None;

    public bool LastTypingDeliveredPartialText { get; private set; }

    private bool UsesWaylandClipboard =>
        _snapshot.ClipboardToolName == LinuxCapabilitySnapshot.WlClipboardToolName;

    public Task<string?> TryGetClipboardTextAsync() =>
        TryGetClipboardTextAsync(int.MaxValue, CancellationToken.None);

    public async Task<string?> TryGetClipboardTextAsync(int maxChars, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxChars);
        ct.ThrowIfCancellationRequested();
        if (maxChars == 0)
        {
            return string.Empty;
        }

        var useWaylandClipboard = UsesWaylandClipboard;
        var fileName = useWaylandClipboard ? "wl-paste" : "xclip";
        IReadOnlyList<string> args = useWaylandClipboard
            ? ["--no-newline"]
            : ["-selection", "clipboard", "-o"];

        try
        {
            if (maxChars != int.MaxValue)
            {
                var bounded = await _ioRunner.RunOneShotAsync(
                    new ProcessCommand(fileName, args),
                    new ProcessOneShotOptions(
                        Timeout: s_clipboardOperationTimeout,
                        StandardError: ProcessCaptureMode.Discard
                    )
                    {
                        MaximumStandardOutputBytes = (int)Math.Min((long)maxChars * 4, int.MaxValue),
                    },
                    ct
                ).ConfigureAwait(false);
                if (!bounded.Succeeded && bounded.Status != ProcessRunStatus.OutputLimitExceeded)
                {
                    return useWaylandClipboard || bounded.Status != ProcessRunStatus.Exited
                        ? null
                        : Truncate(await TryReadCompoundTextAsync(ct).ConfigureAwait(false), maxChars);
                }

                var text = Truncate(bounded.StandardOutputText, maxChars)!;
                return useWaylandClipboard && MayBeNonTextRead(text)
                    ? Truncate(await ReadWaylandCompoundTextOrAsync(text, ct).ConfigureAwait(false), maxChars)
                    : text;
            }

            var result = await RunClipboardToolAsync(
                fileName,
                timeout => _ioRunner.RunAsync(fileName, args, timeout: timeout, ct: ct),
                static run => run.TimedOut
            ).ConfigureAwait(false);
            if (result.TimedOut)
            {
                Trace.WriteLine(
                    $"[TextInsertionService] clipboard read timed out after {s_clipboardOperationTimeout.TotalSeconds:0} seconds and was killed."
                );
                return null;
            }

            // ReSharper disable once InvertIf -- early-return guard clause; inverting would nest the happy path
            if (!result.Started)
            {
                Trace.WriteLine(
                    $"[TextInsertionService] clipboard read failed: {result.StandardError}"
                );
                return null;
            }

            if (result.Succeeded)
            {
                return useWaylandClipboard && MayBeNonTextRead(result.StandardOutput)
                    ? await ReadWaylandCompoundTextOrAsync(result.StandardOutput, ct).ConfigureAwait(false)
                    : result.StandardOutput;
            }

            return useWaylandClipboard ? null : await TryReadCompoundTextAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[TextInsertionService] clipboard read failed: {ex.Message}");
            return null;
        }
    }

    // xclip's default read tries only UTF8_STRING and STRING; some owners offer text only as COMPOUND_TEXT.
    private async Task<string?> TryReadCompoundTextAsync(CancellationToken ct)
    {
        var data = await RunClipboardReadAsync(
            ["-selection", "clipboard", "-o", "-t", "COMPOUND_TEXT"],
            MaxRichClipboardBytes,
            ct
        ).ConfigureAwait(false);
        return data is null ? null : CompoundTextDecoder.TryDecode(data);
    }

    // Mutter and Hyprland bridge an Xwayland COMPOUND_TEXT-only owner with no text type, so wl-paste's
    // default read returns its first type raw: nothing for SAVE_TARGETS/MULTIPLE, undecoded bytes for
    // COMPOUND_TEXT. Those carry escapes, controls or invalid UTF-8 (its Latin-1 bytes), while printable
    // ASCII reads the same in both encodings, so only such reads need the type listing.
    private static bool MayBeNonTextRead(string text) =>
        text.Length == 0
        || text.Any(c => c == '\uFFFD' || (char.IsControl(c) && c is not '\t' and not '\n' and not '\r'));

    // Returns the decoded COMPOUND_TEXT when the clipboard offers no text type, otherwise the default read.
    private async Task<string?> ReadWaylandCompoundTextOrAsync(string defaultRead, CancellationToken ct)
    {
        var listing = await RunClipboardToolReadAsync(
            "wl-paste", ["--list-types"], MaxRichClipboardBytes, ct, retryHang: true).ConfigureAwait(false);
        if (listing is null || !ListingOffersOnlyCompoundText(Encoding.UTF8.GetString(listing)))
        {
            return defaultRead;
        }

        var data = await RunClipboardToolReadAsync(
            "wl-paste",
            ["--no-newline", "-t", "COMPOUND_TEXT"],
            MaxRichClipboardBytes,
            ct,
            retryHang: true
        ).ConfigureAwait(false);
        return data is null ? null : CompoundTextDecoder.TryDecode(data);
    }

    // True when COMPOUND_TEXT is listed but nothing wl-paste would pick as text on its own.
    private static bool ListingOffersOnlyCompoundText(string listing)
    {
        var targets = listing.Split('\n').Select(rawLine => rawLine.Trim()).ToList();
        return targets.Contains("COMPOUND_TEXT")
               && !targets.Any(target =>
                   target.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
                   || target is "UTF8_STRING" or "STRING" or "TEXT");
    }

    private static string? Truncate(string? text, int maxChars)
    {
        if (text is null)
        {
            return null;
        }

        var length = Math.Min(text.Length, maxChars);
        if (length < text.Length && length > 0 && char.IsHighSurrogate(text[length - 1]))
        {
            length--;
        }

        return text[..length];
    }

    public async Task<bool> ClipboardHasNonTextFormatsAsync() =>
        await TryListNonTextFormatsAsync().ConfigureAwait(false) == true;

    public async Task<bool?> ClipboardOffersOnlyTextAsync() =>
        !await TryListNonTextFormatsAsync().ConfigureAwait(false);

    // Null when the listing failed or timed out.
    private async Task<bool?> TryListNonTextFormatsAsync()
    {
        var useWaylandClipboard = UsesWaylandClipboard;
        var fileName = useWaylandClipboard ? "wl-paste" : "xclip";
        IReadOnlyList<string> args = useWaylandClipboard
            ? ["--list-types"]
            : ["-selection", "clipboard", "-o", "-t", "TARGETS"];

        try
        {
            var result = await RunClipboardToolAsync(
                fileName,
                timeout => _ioRunner.RunAsync(fileName, args, timeout: timeout),
                static run => run.TimedOut
            ).ConfigureAwait(false);
            if (result.TimedOut)
            {
                Trace.WriteLine(
                    $"[TextInsertionService] clipboard format listing timed out after {s_clipboardOperationTimeout.TotalSeconds:0} seconds and was killed."
                );
                return null;
            }

            // ReSharper disable once InvertIf -- early-return guard clause; inverting would nest the happy path
            if (!result.Started)
            {
                Trace.WriteLine(
                    $"[TextInsertionService] clipboard format listing failed: {result.StandardError}"
                );
                return null;
            }

            return result.Succeeded ? ListingHasNonTextFormats(result.StandardOutput) : null;
        }
        catch (Exception ex)
        {
            Trace.WriteLine(
                $"[TextInsertionService] clipboard format listing failed: {ex.Message}"
            );
            return null;
        }
    }

    public async Task<IReadOnlyList<ClipboardFormatData>?> TryCaptureRichClipboardAsync()
    {
        try
        {
            if (UsesWaylandClipboard)
            {
                return await TryCaptureWaylandClipboardAsync().ConfigureAwait(false);
            }

            var listing = await RunClipboardReadAsync(["-selection", "clipboard", "-o", "-t", "TARGETS"], MaxRichClipboardBytes)
                .ConfigureAwait(false);
            if (listing is null)
            {
                return null;
            }

            var formats = new List<ClipboardFormatData>();
            var remaining = MaxRichClipboardBytes;
            foreach (var target in RichTargets(Encoding.UTF8.GetString(listing)))
            {
                var data = await RunClipboardReadAsync(["-selection", "clipboard", "-o", "-t", target], remaining)
                    .ConfigureAwait(false);
                if (data is null)
                {
                    return null;
                }

                remaining -= data.Length;
                formats.Add(new ClipboardFormatData(target, data));
            }

            return formats.Count == 0 ? null : formats;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[TextInsertionService] rich clipboard capture failed: {ex.Message}");
            return null;
        }
    }

    // The Wayland snapshot already holds the owner's own text encodings, so it is served as captured.
    public async Task<RichClipboardRestoreResult> TryRestoreRichClipboardAsync(
        string? text,
        IReadOnlyList<ClipboardFormatData> formats,
        Func<Task<bool?>> stillOwnsClipboard
    )
    {
        if (UsesWaylandClipboard)
        {
            return await WaylandDataControlClipboard.TrySetAsync(formats, stillOwnsClipboard).ConfigureAwait(false);
        }

        return await RichClipboardWriter.TrySetAsync(text, formats, stillOwnsClipboard).ConfigureAwait(false);
    }

    // Captures every listed type wl-paste can read exactly, text encodings included: the Wayland
    // restore serves exactly this snapshot instead of rebuilding text the owner may never have
    // offered (an HTML-only copy).
    // The dictated text is staged only after this capture, so the probe, the listing and every
    // read share one budget. Past it the partial snapshot is dropped and the paste goes ahead.
    private async Task<IReadOnlyList<ClipboardFormatData>?> TryCaptureWaylandClipboardAsync()
    {
        using var budget = new CancellationTokenSource(_waylandCaptureBudget, _waylandCaptureClock);
        try
        {
            // Without data-control (GNOME) nothing could restore the snapshot, so skip the transfers.
            if (!await _waylandRichRestoreAvailable().WaitAsync(budget.Token).ConfigureAwait(false))
            {
                return null;
            }

            var listing = await RunClipboardToolReadAsync("wl-paste", ["--list-types"], MaxRichClipboardBytes, budget.Token)
                .ConfigureAwait(false);
            if (listing is null)
            {
                return null;
            }

            var formats = new List<ClipboardFormatData>();
            var remaining = MaxRichClipboardBytes;
            // wl-paste -t text reads text/plain or another text type, never the target named text.
            foreach (var mimeType in ContentTargets(Encoding.UTF8.GetString(listing)).Where(target => target != "text"))
            {
                var data = await RunClipboardToolReadAsync(
                    "wl-paste",
                    ["--no-newline", "-t", mimeType],
                    remaining,
                    budget.Token
                ).ConfigureAwait(false);
                if (data is null)
                {
                    return null;
                }

                remaining -= data.Length;
                formats.Add(new ClipboardFormatData(mimeType, data));
            }

            return formats.Count == 0 ? null : formats;
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            Trace.WriteLine(
                $"[TextInsertionService] Wayland rich clipboard capture timed out after {_waylandCaptureBudget.TotalSeconds:0.#} seconds; pasting without it."
            );
            return null;
        }
    }

    private Task<byte[]?> RunClipboardReadAsync(
        IReadOnlyList<string> args,
        int maxBytes,
        CancellationToken ct = default
    ) =>
        RunClipboardToolReadAsync("xclip", args, maxBytes, ct);

    private async Task<byte[]?> RunClipboardToolReadAsync(
        string fileName,
        IReadOnlyList<string> args,
        int maxBytes,
        CancellationToken ct,
        bool retryHang = false
    )
    {
        var result = await (retryHang
            ? RunClipboardToolAsync(fileName, Run, static run => run.Status == ProcessRunStatus.TimedOut)
            : Run(s_clipboardOperationTimeout)).ConfigureAwait(false);
        return result.Succeeded ? result.StandardOutput : null;

        Task<ProcessRunOutcome> Run(TimeSpan timeout) => _ioRunner.RunOneShotAsync(
            new ProcessCommand(fileName, args),
            new ProcessOneShotOptions(
                Timeout: timeout,
                StandardOutput: ProcessCaptureMode.Binary,
                StandardError: ProcessCaptureMode.Discard
            )
            {
                MaximumStandardOutputBytes = maxBytes,
            },
            ct
        );
    }

    // Without data-control (GNOME) wl-copy and wl-paste wait for keyboard focus, and hang if another
    // window takes it at that moment. A second try works, and gets the full timeout for slow systems.
    private static async Task<T> RunClipboardToolAsync<T>(
        string fileName,
        Func<TimeSpan, Task<T>> run,
        Func<T, bool> timedOut
    )
    {
        if (fileName == "xclip")
        {
            return await run(s_clipboardOperationTimeout).ConfigureAwait(false);
        }

        var first = await run(s_clipboardFirstTryTimeout).ConfigureAwait(false);
        if (!timedOut(first))
        {
            return first;
        }

        Trace.WriteLine($"[TextInsertionService] {fileName} hung and was killed; trying once more.");
        return await run(s_clipboardOperationTimeout).ConfigureAwait(false);
    }

    internal static IEnumerable<string> RichTargets(string listing) =>
        ContentTargets(listing)
            .Where(target => !s_textSafeTargets.Contains(target) && !IsPlainTextType(target));

    // text/plain with or without parameters (text/plain;charset=utf-8), but not text/plain-example.
    private static bool IsPlainTextType(string target)
    {
        if (!target.StartsWith("text/plain", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var rest = target.AsSpan("text/plain".Length).TrimStart();
        return rest.IsEmpty || rest[0] == ';';
    }

    // Every listed target that carries data, text encodings included.
    internal static IEnumerable<string> ContentTargets(string listing) =>
        listing.Split('\n')
            .Select(rawLine => rawLine.Trim())
            .Where(target => target.Length != 0 && !s_protocolTargets.Contains(target))
            .Distinct(StringComparer.Ordinal);

    internal static bool ListingHasNonTextFormats(string listing) => RichTargets(listing).Any();

    public async Task<bool> SetClipboardTextAsync(string text)
    {
        var useWaylandClipboard = UsesWaylandClipboard;
        var fileName = useWaylandClipboard ? "wl-copy" : "xclip";
        // An explicit type stops wl-copy guessing text/html or application/json from the content.
        IReadOnlyList<string> args = useWaylandClipboard
            ? ["--type", "text/plain;charset=utf-8"]
            : ["-selection", "clipboard"];

        try
        {
            var result = await RunClipboardToolAsync(
                fileName,
                // wl-copy/xclip leave a selection-serving daemon holding our stdout pipe; without
                // detachAfterExit every clipboard write would block the full timeout (~5 s) draining it.
                timeout => _ioRunner.RunAsync(
                    fileName, args, standardInput: text, timeout: timeout, detachAfterExit: true),
                static run => run.TimedOut
            ).ConfigureAwait(false);
            if (result.TimedOut)
            {
                Trace.WriteLine(
                    $"[TextInsertionService] clipboard write timed out after {s_clipboardOperationTimeout.TotalSeconds:0} seconds and was killed."
                );
                return false;
            }

            // ReSharper disable once InvertIf -- early-return guard clause; inverting would nest the happy path
            if (!result.Started)
            {
                Trace.WriteLine(
                    $"[TextInsertionService] clipboard write failed: {result.StandardError}"
                );
                return false;
            }

            return result.Succeeded;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[TextInsertionService] clipboard write failed: {ex.Message}");
            return false;
        }
    }

    public Task DelayAsync(TimeSpan delay)
    {
        return Task.Delay(delay);
    }

    public string? GetActiveWindowId()
    {
        // On Wayland, getactivewindow returns the XWayland surface — useless for ydotool/wtype.
        if (_isWayland || !_snapshot.HasXdotool)
        {
            return null;
        }

        var output = RunXdotoolSync(["getactivewindow"]);
        return string.IsNullOrWhiteSpace(output) ? null : output;
    }

    public async Task<bool> ActivateWindowAsync(string windowId)
    {
        // On Wayland we can't focus a window from the client side; the
        // overlay-restore plumbing relies on the compositor having
        // already restored focus by the time we get here.
        if (_isWayland)
        {
            return true;
        }

        if (!_snapshot.HasXdotool)
        {
            return false;
        }

        return await RunWithEnv("xdotool", ["windowactivate", "--sync", windowId], null)
               == 0;
    }

    public Task<bool> SendPasteAsync(bool useTerminalShortcut = false)
    {
        return SendPasteAsync(useTerminalShortcut, static () => Task.FromResult(true));
    }

    public async Task<bool> SendPasteAsync(bool useTerminalShortcut, Func<Task<bool>> maySend)
    {
        // ydotool goes first for the chord: GTK3 native-Wayland windows drop wtype's
        // Ctrl+V (its uploaded keymap misses GTK3's key bindings) while wtype exits 0.
        return await WalkChainAsync(async backend => await maySend() && IsSessionInputAllowed() &&
            backend switch
            {
                InputBackend.Wtype => useTerminalShortcut
                    ? await RunWtypeAsync("-M", "ctrl", "-M", "shift", "v", "-m", "shift", "-m", "ctrl")
                    : await RunWtypeAsync("-M", "ctrl", "v", "-m", "ctrl"),
                InputBackend.Xdotool => useTerminalShortcut
                    ? await SendModifiedKeyAsync(["Control_L", "Shift_L"], "v")
                    : await SendModifiedKeyAsync("Control_L", "v"),
                InputBackend.Ydotool => await RunYdotoolAsync(
                    useTerminalShortcut
                        ? YdotoolBackend.TerminalPasteArgs()
                        : YdotoolBackend.PasteArgs()
                ),
                _ => false,
            },
            preferYdotool: true,
            isPasteChord: true
        );
    }

    public Task<bool> TypeTextAsync(string text)
    {
        return TypeTextAsync(text, unicodeBackendsOnly: false);
    }

    public Task<bool> TypeTextAsync(string text, bool unicodeBackendsOnly)
    {
        return TypeTextAsync(text, unicodeBackendsOnly, null);
    }

    public Task<bool> TypeTextAsync(string text, bool unicodeBackendsOnly, Action? throwIfCanceled)
    {
        // Map newlines to Shift+Enter rather than a bare Return so that
        // dictated paragraph breaks insert a newline instead of submitting
        // in chat boxes (Slack / Discord / web chat / Claude's box), where
        // Enter sends. The strategy layer must keep terminal multiline text
        // out of this method: terminal protocols still deliver Shift+Return
        // as Return, which can submit partial shell commands. The clipboard-
        // paste path is unaffected (pasted multiline text does not submit).
        return WalkChainAsync(
            backend => TypeWithNewlinesAsync(backend, text, throwIfCanceled),
            unicodeBackendsOnly
        );
    }

    private async Task<bool> TypeWithNewlinesAsync(InputBackend backend, string text, Action? throwIfCanceled)
    {
        // Normalize CRLF / lone CR to LF so each line break is one Shift+Enter.
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var segments = normalized.Split('\n');
        var delivered = false;
        for (var i = 0; i < segments.Length; i++)
        {
            if (i > 0)
            {
                throwIfCanceled?.Invoke();
                if (!await SendShiftEnterAsync(backend))
                {
                    return FailPartway(delivered);
                }

                // A landed Shift+Enter is itself delivery: it puts a newline in the
                // target even when every segment so far was empty (leading/blank
                // lines). Count it so a later failure fails closed instead of letting
                // the chain retype from scratch and duplicate the newline.
                delivered = true;
            }

            var segment = segments[i];
            if (segment.Length == 0)
            {
                continue;
            }

            var runs = backend == InputBackend.Wtype ? SplitForWtypeKeycodes(segment) : [segment];
            foreach (var run in runs)
            {
                throwIfCanceled?.Invoke();
                if (!await TypeSegmentAsync(backend, run))
                {
                    return FailPartway(delivered);
                }

                delivered = true;
            }
        }

        return true;

        // A failure after at least one segment already reached the target means
        // retrying — with this backend or the next — would retype from the start
        // and duplicate what's already there (or resubmit a partial shell command
        // in a terminal). Stop the chain instead of risking a silent duplicate.
        bool FailPartway(bool hasDelivered)
        {
            if (!hasDelivered && !LastTypingDeliveredPartialText)
            {
                return false;
            }

            _abortChainAfterAttempt = true;
            LastTypingDeliveredPartialText = true;
            if (LastFailureReason == InsertionFailureReason.None)
            {
                LastFailureReason = InsertionFailureReason.PartialTypingFailure;
            }

            return false;
        }
    }

    // wtype gives each new character the next evdev code (1, 2, 3, ...), but Chromium derives the
    // DOM keyCode from that code for anything other than an ASCII letter or digit. Punctuation on
    // code 1 (Escape) is dropped, and on 14 (Backspace) it deletes the previous character. So each
    // wtype run takes code 1 with a release-only VoidSymbol, which no client acts on, and types at
    // most 12 distinct characters, keeping them on the digit row's codes 2-13.
    internal const int MaxDistinctCharactersPerWtypeRun = 12;

    internal static List<string> SplitForWtypeKeycodes(string text)
    {
        var runs = new List<string>();
        var distinct = new HashSet<Rune>();
        var start = 0;
        var index = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (distinct.Count == MaxDistinctCharactersPerWtypeRun && !distinct.Contains(rune))
            {
                runs.Add(text[start..index]);
                start = index;
                distinct.Clear();
            }

            distinct.Add(rune);
            index += rune.Utf16SequenceLength;
        }

        if (index > start)
        {
            runs.Add(text[start..index]);
        }

        return runs;
    }

    private async Task<bool> TypeSegmentAsync(InputBackend backend, string segment)
    {
        return backend switch
        {
            InputBackend.Wtype => await RunWtypeAsync("-p", "VoidSymbol", "--", segment),
            InputBackend.Xdotool => await RunWithEnv(
                "xdotool",
                ["type", "--clearmodifiers", "--delay", "8", "--", segment],
                null
            ) == 0,
            InputBackend.Ydotool => await RunYdotoolAsync(YdotoolBackend.TypeArgs(segment)),
            _ => false,
        };
    }

    private async Task<bool> SendShiftEnterAsync(InputBackend backend)
    {
        return backend switch
        {
            InputBackend.Wtype => await RunWtypeAsync("-M", "shift", "-k", "Return", "-m", "shift"),
            InputBackend.Xdotool => await RunWithEnv(
                "xdotool",
                ["key", "--clearmodifiers", "shift+Return"],
                null
            ) == 0,
            InputBackend.Ydotool => await RunYdotoolAsync(YdotoolBackend.ShiftEnterArgs()),
            _ => false,
        };
    }

    public Task<bool> SendCopyAsync(bool useTerminalShortcut) =>
        SendCopyAsync(useTerminalShortcut, CancellationToken.None);

    public async Task<bool> SendCopyAsync(bool useTerminalShortcut, CancellationToken cancellation)
    {
        return await WalkChainAsync(async backend =>
            backend switch
            {
                InputBackend.Wtype => useTerminalShortcut
                    ? await RunWtypeAsync("-M", "ctrl", "-M", "shift", "c", "-m", "shift", "-m", "ctrl")
                    : await RunWtypeAsync("-M", "ctrl", "c", "-m", "ctrl"),
                InputBackend.Xdotool => useTerminalShortcut
                    ? await SendModifiedKeyAsync(["Control_L", "Shift_L"], "c")
                    : await SendModifiedKeyAsync("Control_L", "c"),
                InputBackend.Ydotool => await RunYdotoolAsync(
                    useTerminalShortcut ? YdotoolBackend.TerminalCopyArgs() : YdotoolBackend.CopyArgs()
                ),
                _ => false,
            },
            cancellation: cancellation
        );
    }

    public async Task<bool> SendEnterAsync()
    {
        return await WalkChainAsync(async backend =>
            backend switch
            {
                InputBackend.Wtype => await RunWtypeAsync("-k", "Return"),
                InputBackend.Xdotool => await RunWithEnv(
                    "xdotool",
                    ["key", "--clearmodifiers", "Return"],
                    null
                ) == 0,
                InputBackend.Ydotool => await RunYdotoolAsync(YdotoolBackend.EnterArgs()),
                _ => false,
            }
        );
    }

    /// <summary>
    ///     Re-reads the capability snapshot and rebuilds the backend chain
    ///     in place. Called from the SnapshotChanged subscription so that
    ///     the live singleton picks up newly-installed tools (ydotool
    ///     daemon, wtype, etc.) without an app restart.
    /// </summary>
    internal void ApplyRefreshedSnapshot(LinuxCapabilitySnapshot snapshot)
    {
        var newChain = BuildChain(snapshot);
        var newDisabled = new HashSet<InputBackend>();
        _snapshot = snapshot;
        _chain = newChain;
        _disabled = newDisabled;
        LastFailureReason = InsertionFailureReason.None;
    }

    private void OnSnapshotChanged(object? sender, LinuxCapabilitySnapshot snapshot)
    {
        ApplyRefreshedSnapshot(snapshot);
    }

    private async Task<bool> WalkChainAsync(
        Func<InputBackend, Task<bool>> attempt,
        bool unicodeBackendsOnly = false,
        bool preferYdotool = false,
        bool isPasteChord = false,
        CancellationToken cancellation = default
    )
    {
        var chain = preferYdotool ? _chain.OrderBy(b => b != InputBackend.Ydotool).ToList() : _chain;
        var disabled = _disabled;
        LastFailureReason = InsertionFailureReason.None;
        _abortChainAfterAttempt = false;
        LastTypingDeliveredPartialText = false;
        if (chain.Count == 0)
        {
            LastFailureReason = InsertionFailureReason.NoWaylandTypingTool;
            return false;
        }

        var anyAttempted = false;
        var wtypeRestriction = InsertionFailureReason.None;
        var skippedBackendForThisText = false;
        // ReSharper disable once ForeachCanBePartlyConvertedToQueryUsingAnotherGetEnumerator -- body awaits and mutates state; the explicit disabled-backend guard is clearer than a LINQ Where
        foreach (var backend in chain)
        {
            if (disabled.Contains(backend))
            {
                continue;
            }

            if (unicodeBackendsOnly && IsAsciiOnly(backend))
            {
                skippedBackendForThisText = true;
                continue;
            }

            // XWayland ignores wtype's uploaded keymap: typed text arrives as unrelated
            // keys and chords are dropped, yet wtype still exits 0.
            if (backend == InputBackend.Wtype)
            {
                wtypeRestriction = await _wtypeRestriction(isPasteChord);
                if (wtypeRestriction != InsertionFailureReason.None)
                    continue;
            }

            // A compositor or X server probe may have waited through a session lock or a cancel.
            // Check again for every backend, including ydotool after skipping wtype.
            if (cancellation.IsCancellationRequested || !IsSessionInputAllowed())
            {
                return false;
            }

            anyAttempted = true;
            if (await attempt(backend))
            {
                return true;
            }

            if (_abortChainAfterAttempt)
            {
                break;
            }
        }

        // Skipping a working backend for this text does not indicate a setup problem.
        if (!anyAttempted && !skippedBackendForThisText)
        {
            LastFailureReason = wtypeRestriction == InsertionFailureReason.None
                ? InsertionFailureReason.NoWaylandTypingTool
                : wtypeRestriction;
        }

        return false;
    }

    private bool IsSessionInputAllowed()
    {
        if (_inputAllowed?.Invoke() != false)
        {
            return true;
        }

        LastFailureReason = InsertionFailureReason.SessionLocked;
        // An unlock before the next backend must not let this input go on.
        _abortChainAfterAttempt = true;
        return false;
    }

    private async Task<InsertionFailureReason> GetWtypeRestrictionAsync(bool paste, Func<Task<uint?>> readXInputFocus)
    {
        if (!_isWayland)
            return InsertionFailureReason.None;

        if (_snapshot.Compositor is not ("labwc" or "sway"))
            return await IsHyprlandFocusedWindowXWaylandAsync().ConfigureAwait(false)
                ? InsertionFailureReason.WtypeXWaylandTarget : InsertionFailureReason.None;

        if (_snapshot.Compositor != "sway" || await ReadSwayFocusAsync().ConfigureAwait(false) is not { } focus)
        {
            // labwc has no Sway tree. Also use this when swaymsg is unavailable.
            // None and PointerRoot are not focused X clients. A remembered active
            // window alone cannot establish which surface has keyboard focus now.
            return await readXInputFocus().ConfigureAwait(false) switch
            {
                0 or 1 => InsertionFailureReason.None,
                null => InsertionFailureReason.WtypeTargetUnverified,
                _ => InsertionFailureReason.WtypeXWaylandTarget,
            };
        }

        if (focus.XWayland)
            return InsertionFailureReason.WtypeXWaylandTarget;

        // A native GTK3 widget only drops wtype's paste chord. Use the
        // same tree snapshot for both checks, including floating windows.
        if (paste && focus.NativePid is { } pid
            && await IsGtk3OrUnverifiableTargetAsync(() => File.ReadAllLinesAsync($"/proc/{pid}/maps")).ConfigureAwait(false))
            return InsertionFailureReason.WtypeGtk3PasteTarget;
        return InsertionFailureReason.None;
    }

    private async Task<(bool XWayland, int? NativePid)?> ReadSwayFocusAsync()
    {
        try
        {
            var result = await _ioRunner.RunAsync(
                "swaymsg",
                ["-t", "get_tree", "-r"],
                timeout: s_focusedWindowProbeTimeout
            ).ConfigureAwait(false);
            return result.Succeeded && !string.IsNullOrWhiteSpace(result.StandardOutput)
                ? FindSwayFocus(result.StandardOutput) : null;
        }
        catch (Exception ex)
            when (ex is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"[TextInsertionService] sway focused-window probe failed: {ex.GetType().Name}");
            return null;
        }
    }

    // A target in another user or namespace hides its maps. That can't rule GTK3 out, and a
    // dropped wtype chord still exits 0, so an unreadable target skips the chord too.
    internal static async Task<bool> IsGtk3OrUnverifiableTargetAsync(Func<Task<string[]>> readMaps)
    {
        try
        {
            return IsGtk3WidgetProcess(await readMaps().ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"[TextInsertionService] sway focused-window toolkit unreadable: {ex.Message}");
            return true;
        }
    }

    internal static (bool XWayland, int? NativePid)? FindSwayFocus(string treeJson)
    {
        using var doc = JsonDocument.Parse(treeJson);
        return FindFocused(doc.RootElement);

        static (bool XWayland, int? NativePid)? FindFocused(JsonElement node)
        {
            if (node.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (node.TryGetProperty("focused", out var focused) && focused.ValueKind == JsonValueKind.True)
            {
                if (!node.TryGetProperty("shell", out var shell) || shell.ValueKind != JsonValueKind.String)
                    return null;
                if (shell.ValueEquals("xwayland"))
                    return (true, null);
                if (shell.ValueEquals("xdg_shell"))
                    return (false, node.TryGetProperty("pid", out var pid)
                        && pid.ValueKind == JsonValueKind.Number && pid.TryGetInt32(out var value)
                        && value > 0 ? value : null);
                return null;
            }

            foreach (var children in (string[])["nodes", "floating_nodes"])
            {
                if (!node.TryGetProperty(children, out var list) || list.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var child in list.EnumerateArray())
                {
                    if (FindFocused(child) is { } found)
                    {
                        return found;
                    }
                }
            }

            return null;
        }
    }

    internal static bool IsGtk3WidgetProcess(IEnumerable<string> mapsLines)
    {
        var hasGtk3 = false;
        foreach (var line in mapsLines)
        {
            if (s_ownShortcutToolkitMarkers.Any(marker => line.Contains(marker, StringComparison.Ordinal)))
            {
                return false;
            }

            hasGtk3 |= line.Contains("/libgtk-3.so", StringComparison.Ordinal);
        }

        return hasGtk3;
    }

    private async Task<bool> IsHyprlandFocusedWindowXWaylandAsync()
    {
        if (!_isWayland || _snapshot.Compositor != "hyprland")
        {
            return false;
        }

        try
        {
            var result = await _ioRunner.RunAsync(
                "hyprctl",
                ["activewindow", "-j"],
                timeout: s_focusedWindowProbeTimeout
            ).ConfigureAwait(false);
            if (!result.Succeeded || string.IsNullOrWhiteSpace(result.StandardOutput))
            {
                return false;
            }

            using var doc = JsonDocument.Parse(result.StandardOutput);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("xwayland", out var xwayland)
                   && xwayland.ValueKind == JsonValueKind.True;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException)
        {
            Trace.WriteLine($"[TextInsertionService] hyprctl focused-window probe failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    ///     Build the ordered list of backends to try. Ordering is the heart
    ///     of this phase: GNOME / KDE Wayland get ydotool first because
    ///     wtype is doomed there; wlroots compositors (Hyprland / Sway /
    ///     unknown wlroots-shaped sessions) keep wtype as the canonical
    ///     fast path; X11 stays xdotool-only.
    /// </summary>
    private static List<InputBackend> BuildChain(LinuxCapabilitySnapshot snapshot)
    {
        var chain = new List<InputBackend>();

        if (snapshot.SessionType == "Wayland")
        {
            var ydotoolUsable = snapshot is { HasYdotool: true, HasYdotoolSocket: true };
            if (snapshot.CompositorRejectsWtype)
            {
                if (ydotoolUsable)
                {
                    chain.Add(InputBackend.Ydotool);
                }

                if (snapshot.HasWtype)
                {
                    chain.Add(InputBackend.Wtype);
                }
            }
            else
            {
                if (snapshot.HasWtype)
                {
                    chain.Add(InputBackend.Wtype);
                }

                if (ydotoolUsable)
                {
                    chain.Add(InputBackend.Ydotool);
                }
            }

            // xdotool is never added on Wayland: XTEST reaches only XWayland
            // surfaces and can exit 0 even when the native-Wayland target received
            // nothing. The XWayland probe only excludes unsuitable wtype calls.
        }
        else if (snapshot.HasXdotool)
        {
            chain.Add(InputBackend.Xdotool);
        }

        return chain;
    }

    private Task<bool> SendModifiedKeyAsync(string modifier, string key)
    {
        return SendModifiedKeyAsync([modifier], key);
    }

    // Holds every modifier down (in order), taps the key, then releases the
    // modifiers in reverse — so Ctrl+Shift+C etc. arrive as a real chord. Only
    // modifiers that actually went down are released, so a failed keydown never
    // leaves a stuck modifier.
    private async Task<bool> SendModifiedKeyAsync(IReadOnlyList<string> modifiers, string key)
    {
        var pressed = new List<string>(modifiers.Count);
        var allDown = true;
        foreach (var modifier in modifiers)
        {
            if (await RunWithEnv("xdotool", ["keydown", "--clearmodifiers", modifier], null) == 0)
            {
                pressed.Add(modifier);
            }
            else
            {
                allDown = false;
                break;
            }
        }

        var keySent = false;
        try
        {
            if (allDown)
            {
                keySent = await RunWithEnv("xdotool", ["key", key], null) == 0;
            }
        }
        finally
        {
            for (var i = pressed.Count - 1; i >= 0; i--)
            {
                await RunWithEnv("xdotool", ["keyup", pressed[i]], null);
            }
        }

        return allDown && keySent;
    }

    private static bool IsCommandAvailable(string command)
    {
        return SystemCommandAvailabilityService.IsCommandAvailable(command);
    }

    private string? RunXdotoolSync(IReadOnlyList<string> arguments)
    {
        try
        {
            var result = _ioRunner.RunProbe(
                new ProcessCommand("xdotool", arguments),
                new ProcessOneShotOptions(Timeout: TimeSpan.FromSeconds(1))
            );
            return result.Succeeded ? result.StandardOutputText.Trim() : null;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[TextInsertionService] xdotool failed: {ex.Message}");
            return null;
        }
    }

    private async Task<bool> RunWtypeAsync(params string[] args)
    {
        // Capture stderr to detect compositor rejection and disable wtype permanently —
        // without this every dictation on GNOME/KDE Wayland wastes ~225 ms on a doomed backend.
        if (_processRunnerWithStderr is null)
        {
            return await RunWithEnv("wtype", args, null) == 0;
        }

        var (exitCode, stderr) = await _processRunnerWithStderr("wtype", args)
            .ConfigureAwait(false);
        if (exitCode == 0 || !IsWtypeCompositorRejection(stderr))
        {
            return exitCode == 0;
        }

        _disabled.Add(InputBackend.Wtype);
        // First-failing backend's reason wins — keep an earlier specific diagnostic.
        if (LastFailureReason == InsertionFailureReason.None)
        {
            LastFailureReason = InsertionFailureReason.WtypeCompositorUnsupported;
        }

        // Reached only on the compositor-rejection path, where exitCode is always non-zero.
        return false;
    }

    private static bool IsWtypeCompositorRejection(string stderr)
    {
        return !string.IsNullOrEmpty(stderr)
               && (
                   stderr.Contains("Compositor does not support", StringComparison.OrdinalIgnoreCase)
                   || stderr.Contains("virtual keyboard", StringComparison.OrdinalIgnoreCase)
               );
    }

    private async Task<bool> RunYdotoolAsync(IReadOnlyList<string> args)
    {
        var env = YdotoolBackend.BuildEnv(_snapshot.YdotoolSocketPath);
        if (env is null)
        {
            if (LastFailureReason == InsertionFailureReason.None)
            {
                LastFailureReason = InsertionFailureReason.YdotoolSocketUnreachable;
            }

            _disabled.Add(InputBackend.Ydotool);
            return false;
        }

        var exit = await RunWithEnv(YdotoolBackend.ExecutableName, args, env);
        if (exit == 0)
        {
            return true;
        }

        // Almost always EACCES on /dev/uinput (uaccess didn't apply, not in input group)
        // or a wedged socket. Mark as sticky — disable for this process lifetime so the
        // chain skips ydotool rather than spawning it on every subsequent dictation.
        if (LastFailureReason == InsertionFailureReason.None)
        {
            LastFailureReason = InsertionFailureReason.YdotoolSocketUnreachable;
        }

        _disabled.Add(InputBackend.Ydotool);
        return false;
    }

    private Task<int> RunWithEnv(
        string fileName,
        IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string>? env
    )
    {
        return _processRunner(fileName, args, env);
    }

    private async Task<int> DefaultProcessRunnerWithEnv(
        string fileName,
        IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string>? env
    )
    {
        try
        {
            var result = await _ioRunner.RunAsync(
                fileName,
                args,
                environment: env,
                timeout: s_injectorProcessTimeout
            ).ConfigureAwait(false);
            if (result.TimedOut)
            {
                // Killing xdotool mid-run can leave an unknown prefix in the target,
                // even on the first segment. Never retry that text via a paste.
                if (result.Started && fileName == "xdotool"
                    && args is ["type", ..] or ["key", "--clearmodifiers", "shift+Return"])
                    LastTypingDeliveredPartialText = true;

                Trace.WriteLine(
                    $"[TextInsertionService] {fileName} timed out after {s_injectorProcessTimeout.TotalSeconds:0} seconds and was killed."
                );
                return -1;
            }

            // ReSharper disable once InvertIf -- early-return guard clause; inverting would nest the happy path
            if (!result.Started)
            {
                Trace.WriteLine(
                    $"[TextInsertionService] {fileName} failed: {result.StandardError}"
                );
                return -1;
            }

            return result.ExitCode;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[TextInsertionService] {fileName} failed: {ex.Message}");
            return -1;
        }
    }

    private async Task<(int exitCode, string stderr)> DefaultProcessRunnerWithStderr(
        string fileName,
        IReadOnlyList<string> args
    )
    {
        try
        {
            var result = await _ioRunner.RunAsync(
                fileName,
                args,
                timeout: s_injectorProcessTimeout
            ).ConfigureAwait(false);
            if (result.TimedOut)
            {
                Trace.WriteLine(
                    $"[TextInsertionService] {fileName} timed out after {s_injectorProcessTimeout.TotalSeconds:0} seconds and was killed."
                );
                return (-1, string.Empty);
            }

            // ReSharper disable once InvertIf -- early-return guard clause; inverting would nest the happy path
            if (!result.Started)
            {
                Trace.WriteLine(
                    $"[TextInsertionService] {fileName} failed: {result.StandardError}"
                );
                return (-1, string.Empty);
            }

            return (result.ExitCode, result.StandardError);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[TextInsertionService] {fileName} failed: {ex.Message}");
            return (-1, string.Empty);
        }
    }

    private enum InputBackend
    {
        // ReSharper disable once UnusedMember.Local -- zero-value sentinel so default(InputBackend) is not a real backend
        None,
        Xdotool,
        Wtype,
        Ydotool,
    }

    internal delegate Task<int> ProcessRunnerWithEnv(
        string fileName,
        IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string>? env
    );
}
