using System.Diagnostics;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services.ActiveWindow;

namespace TypeWhisper.Linux.Services;

/// <summary>The provider that finds, activates and reports windows for a profile's target app.</summary>
internal sealed record TargetAppBackend(IActiveWindowProvider Provider, IAppWindowLocator Locator);

internal enum TargetAppOutcome
{
    /// <summary>The app's window was brought to the front.</summary>
    Activated,
    /// <summary>The app's window was in front already, so nothing needs undoing.</summary>
    AlreadyInFront,
    /// <summary>None of the user's processes with that name has a window.</summary>
    NotOpen,
    /// <summary>This desktop offers no way to bring another app's window forward.</summary>
    Unsupported,
    /// <summary>The window didn't take the focus, looking for it took too long, or a new dictation was recording.</summary>
    ActivationFailed,
    /// <summary>The app's focused field is a password field, which never receives dictation.</summary>
    PasswordField,
    /// <summary>AT-SPI couldn't read the focused field's role, so it may be a password field.</summary>
    FieldUnchecked,
}

/// <param name="WindowId">The target window, as the backend's snapshots report it.</param>
/// <param name="ReturnToWindowId">The window to go back to afterwards; null when there is none.</param>
/// <param name="FieldConfirmed">Whether AT-SPI reported an editable field with the focus in the target window.</param>
internal sealed record TargetAppActivation(
    TargetAppOutcome Outcome,
    string App,
    TargetAppBackend? Backend = null,
    string? WindowId = null,
    string? ReturnToWindowId = null,
    bool FieldConfirmed = false
)
{
    public bool CanInsert => Outcome is TargetAppOutcome.Activated or TargetAppOutcome.AlreadyInFront;

    /// <summary>The dictation generation at delivery start; a later one means a newer dictation began.</summary>
    public int Session { get; init; }
}

/// <summary>
///     Sends a dictation to the app a profile names instead of the window it started in, such as a chat app next to a
///     game: brings that app's window to the front, waits until it has the focus and, where AT-SPI runs, until a text
///     field there has it, and afterwards returns to the window the user came from.
/// </summary>
internal sealed class TargetAppSwitcher(
    Func<TargetAppBackend?> backend,
    Func<IAtSpiEventClient?> atSpiClient,
    Func<bool> isAnotherSessionRecording,
    Func<string, TargetAppMatcher>? matcherFactory = null,
    Func<TimeSpan, CancellationToken, Task>? delay = null,
    Func<int>? recordingSession = null,
    IFocusedFieldProbe? focusedField = null
)
{
    private static readonly TimeSpan s_lookupBudget = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan s_focusPoll = TimeSpan.FromMilliseconds(50);
    private const int FocusPollAttempts = 20;
    // An app moves the focus into its text field a moment after it comes to the front.
    private const int FieldPollAttempts = 8;
    // Time for the app to read the pasted text and take Enter before the focus leaves it.
    private static readonly TimeSpan s_returnDelay = TimeSpan.FromMilliseconds(200);

    private readonly Func<string, TargetAppMatcher> _matcherFactory = matcherFactory ?? (static app => new TargetAppMatcher(app));
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;
    private readonly Func<int> _recordingSession = recordingSession ?? (static () => 0);

    public async Task<TargetAppActivation> ActivateAsync(string app, CancellationToken ct)
    {
        var session = _recordingSession();
        if (backend() is not { } windows)
        {
            Trace.WriteLine($"[TargetApp] No backend can bring '{app}' to the front on this desktop.");
            return new TargetAppActivation(TargetAppOutcome.Unsupported, app);
        }

        // Another dictation's window snapshot and profile match would follow the focus change.
        if (isAnotherSessionRecording())
        {
            Trace.WriteLine("[TargetApp] Not switching windows while another dictation records.");
            return new TargetAppActivation(TargetAppOutcome.ActivationFailed, app, windows);
        }

        var front = await ActiveWindowIdAsync(windows, ct).ConfigureAwait(false);
        string? windowId;
        bool timedOut;
        using (var lookup = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            lookup.CancelAfter(s_lookupBudget);
            try
            {
                windowId = await windows.Locator.TryFindAppWindowAsync(_matcherFactory(app), lookup.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                windowId = null;
            }

            timedOut = lookup.IsCancellationRequested;
        }

        ct.ThrowIfCancellationRequested();
        if (windowId is null)
        {
            Trace.WriteLine($"[TargetApp] '{app}' {(timedOut ? "took too long to find" : "has no window")} ({windows.Provider.Name}).");
            return new TargetAppActivation(timedOut ? TargetAppOutcome.ActivationFailed : TargetAppOutcome.NotOpen, app, windows);
        }

        var atSpi = atSpiClient() is { IsRunning: true } client ? client : null;
        // A dictation that started during the lookup must keep its window.
        if (isAnotherSessionRecording())
        {
            return new TargetAppActivation(TargetAppOutcome.ActivationFailed, app, windows);
        }

        if (front == windowId)
        {
            return await CheckFieldAsync(
                new TargetAppActivation(TargetAppOutcome.AlreadyInFront, app, windows, windowId), atSpi, null, ct
            ).ConfigureAwait(false);
        }

        var activation = new TargetAppActivation(TargetAppOutcome.Activated, app, windows, windowId, front)
        {
            Session = session,
        };
        var focusBefore = atSpi?.CurrentFocusedElement;
        try
        {
            if (!await ActivateAndConfirmAsync(windows, windowId, ct).ConfigureAwait(false))
            {
                Trace.WriteLine($"[TargetApp] '{app}' window {windowId} didn't take the focus.");
                await ReturnAsync(activation).ConfigureAwait(false);
                return activation with { Outcome = TargetAppOutcome.ActivationFailed };
            }

            var checkedActivation = await CheckFieldAsync(activation, atSpi, focusBefore, ct).ConfigureAwait(false);
            if (!checkedActivation.CanInsert)
            {
                await ReturnAsync(checkedActivation).ConfigureAwait(false);
            }

            return checkedActivation;
        }
        catch (OperationCanceledException)
        {
            // Canceled once the app may be in front: go back as after a delivery.
            await ReturnAsync(activation).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Whether the target still has the focus and no new dictation records, checked right before input.</summary>
    public async Task<bool> IsStillInFrontAsync(TargetAppActivation activation, CancellationToken ct)
    {
        return activation is { Backend: { } windows, WindowId: { } target }
               && await ActiveWindowIdAsync(windows, ct).ConfigureAwait(false) == target
               && !isAnotherSessionRecording();
    }

    /// <summary>
    ///     <see cref="IsStillInFrontAsync" />, and the focus hasn't moved to a password field or one that can't be
    ///     checked. Asks the app only once, so it adds no wait for apps that report no focus.
    /// </summary>
    public async Task<bool> CanStillInsertAsync(TargetAppActivation activation, CancellationToken ct)
    {
        // The window comes last: it has to be right at the moment of the keystrokes.
        return activation.Backend is not null
               && await ProbeFocusedFieldAsync(activation, false, ct).ConfigureAwait(false)
                   is not (FocusedField.Password or FocusedField.Unchecked)
               && await IsStillInFrontAsync(activation, ct).ConfigureAwait(false);
    }

    /// <summary>Returns to the window the user came from, unless they moved on or started another dictation meanwhile. Never throws.</summary>
    public async Task ReturnAsync(TargetAppActivation activation)
    {
        if (activation is not { Backend: { } windows, WindowId: { } target, ReturnToWindowId: { } returnTo })
        {
            return;
        }

        try
        {
            await _delay(s_returnDelay, CancellationToken.None).ConfigureAwait(false);
            if (await ActiveWindowIdAsync(windows, CancellationToken.None).ConfigureAwait(false) != target
                || isAnotherSessionRecording()
                || _recordingSession() != activation.Session)
            {
                Trace.WriteLine("[TargetApp] Focus moved on or a new dictation started; not returning.");
                return;
            }

            using var budget = new CancellationTokenSource(s_lookupBudget);
            var returned = await windows.Locator.TryActivateAppWindowAsync(returnTo, budget.Token).ConfigureAwait(false);
            Trace.WriteLine($"[TargetApp] Returned to the starting window: {returned}.");
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[TargetApp] Return failed: {ex.GetType().Name}");
        }
    }

    private async Task<bool> ActivateAndConfirmAsync(TargetAppBackend windows, string windowId, CancellationToken ct)
    {
        bool requested;
        using (var budget = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            budget.CancelAfter(s_lookupBudget);
            requested = await windows.Locator.TryActivateAppWindowAsync(windowId, budget.Token).ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
        if (!requested)
        {
            return false;
        }

        for (var attempt = 0; attempt < FocusPollAttempts; attempt++)
        {
            if (await ActiveWindowIdAsync(windows, ct).ConfigureAwait(false) == windowId)
            {
                return true;
            }

            await _delay(s_focusPoll, ct).ConfigureAwait(false);
        }

        return false;
    }

    // Confirms an editable field that is not a password field. Asks the target first, since focus events need
    // correction learning and GTK4 stops sending them. A focused field that can't be checked is refused, since it
    // may be a password field. An app that exposes nothing still gets the text, but unconfirmed, so the caller
    // presses Enter only where the profile allows it.
    private async Task<TargetAppActivation> CheckFieldAsync(
        TargetAppActivation activation,
        IAtSpiEventClient? atSpi,
        AtSpiElementRef? focusBefore,
        CancellationToken ct
    )
    {
        // ReSharper disable once SwitchStatementMissingSomeEnumCasesNoDefault -- NotFound goes on to the focus events below.
        switch (await ProbeFocusedFieldAsync(activation, true, ct).ConfigureAwait(false))
        {
            case FocusedField.Password:
                return PasswordFieldFocused(activation);
            case FocusedField.Unchecked:
                return FieldNotChecked(activation);
            case FocusedField.Editable:
                return activation with { FieldConfirmed = true };
            case FocusedField.NotEditable:
                return activation;
        }

        if (atSpi is null)
        {
            return activation;
        }

        var field = atSpi.CurrentFocusedElement;
        for (var attempt = 0; attempt < FieldPollAttempts && activation.Outcome is TargetAppOutcome.Activated
                                                         && (field is null || field == focusBefore); attempt++)
        {
            await _delay(s_focusPoll, ct).ConfigureAwait(false);
            field = atSpi.CurrentFocusedElement;
        }

        if (field is not { IsValid: true } focused
            || (activation.Outcome is TargetAppOutcome.Activated && field == focusBefore))
        {
            return activation;
        }

        bool? password;
        try
        {
            password = await atSpi.IsPasswordFieldAsync(focused).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[TargetApp] Role check failed: {ex.GetType().Name}");
            password = null;
        }

        switch (password)
        {
            case true:
                return PasswordFieldFocused(activation);
            case null:
                return FieldNotChecked(activation);
        }

        try
        {
            var confirmed = await atSpi.IsElementFocusedAsync(focused).ConfigureAwait(false) == true
                            && await atSpi.IsElementEditableAsync(focused).ConfigureAwait(false) == true;
            return activation with { FieldConfirmed = confirmed };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[TargetApp] Field check failed: {ex.GetType().Name}");
            return activation;
        }
    }

    private static TargetAppActivation PasswordFieldFocused(TargetAppActivation activation)
    {
        Trace.WriteLine($"[TargetApp] '{activation.App}' has a password field focused.");
        return activation with { Outcome = TargetAppOutcome.PasswordField };
    }

    private static TargetAppActivation FieldNotChecked(TargetAppActivation activation)
    {
        Trace.WriteLine($"[TargetApp] '{activation.App}' has a focused field that couldn't be checked.");
        return activation with { Outcome = TargetAppOutcome.FieldUnchecked };
    }

    private async Task<FocusedField> ProbeFocusedFieldAsync(TargetAppActivation activation, bool waitForFocus, CancellationToken ct)
    {
        // A target the user already left is caught by the focus check before the keystrokes.
        if (focusedField is null
            || await ActiveWindowAsync(activation.Backend!, ct).ConfigureAwait(false) is not { } window
            || window.WindowId != activation.WindowId)
        {
            return FocusedField.NotFound;
        }

        var field = await focusedField.CheckAsync(window.ProcessId, window.Title, waitForFocus, ct).ConfigureAwait(false);
        Trace.WriteLine($"[TargetApp] Focused field in '{activation.App}': {field}.");
        return field;
    }

    private static async Task<string?> ActiveWindowIdAsync(TargetAppBackend windows, CancellationToken ct)
    {
        return (await ActiveWindowAsync(windows, ct).ConfigureAwait(false))?.WindowId;
    }

    private static async Task<ActiveWindowSnapshot?> ActiveWindowAsync(TargetAppBackend windows, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromMilliseconds(500));
        try
        {
            return await windows.Provider.TryGetActiveWindowAsync(budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }
}
