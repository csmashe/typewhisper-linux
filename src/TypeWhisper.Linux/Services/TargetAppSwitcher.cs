using System.Diagnostics;
using TypeWhisper.Core.Interfaces;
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
    /// <summary>The window was found but didn't take the focus, or a new dictation was recording.</summary>
    ActivationFailed,
    /// <summary>The app's focused field is a password field, which never receives dictation.</summary>
    PasswordField,
}

/// <param name="WindowId">The target window, as the backend's snapshots report it.</param>
/// <param name="ReturnToWindowId">The window to go back to afterwards; null when there is none.</param>
/// <param name="FieldConfirmed">Whether AT-SPI saw an editable field take the focus in the target window.</param>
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

    /// <summary>The xdotool window ID, which TextInsertionService re-activates before pasting on X11; null elsewhere.</summary>
    public string? X11WindowId => Backend?.Provider is XdotoolActiveWindowProvider ? WindowId : null;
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
    Func<TimeSpan, CancellationToken, Task>? delay = null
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

    public async Task<TargetAppActivation> ActivateAsync(string app, CancellationToken ct)
    {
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
        using (var lookup = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            lookup.CancelAfter(s_lookupBudget);
            windowId = await windows.Locator.TryFindAppWindowAsync(_matcherFactory(app), lookup.Token).ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
        if (windowId is null)
        {
            Trace.WriteLine($"[TargetApp] '{app}' has no window ({windows.Provider.Name}).");
            return new TargetAppActivation(TargetAppOutcome.NotOpen, app, windows);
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

        var activation = new TargetAppActivation(TargetAppOutcome.Activated, app, windows, windowId, front);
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
            if (checkedActivation.Outcome is TargetAppOutcome.PasswordField)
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

    /// <summary>Returns to the window the user came from, unless they moved on meanwhile. Never throws.</summary>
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
                || isAnotherSessionRecording())
            {
                Trace.WriteLine("[TargetApp] Focus moved on or a new dictation records; not returning.");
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

    // Waits briefly for a focus change into the target, then confirms an editable field that is not a password
    // field. Without AT-SPI nothing is confirmed, so the caller presses Enter only where the profile allows it.
    private async Task<TargetAppActivation> CheckFieldAsync(
        TargetAppActivation activation,
        IAtSpiEventClient? atSpi,
        AtSpiElementRef? focusBefore,
        CancellationToken ct
    )
    {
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

        try
        {
            var password = await atSpi.IsPasswordFieldAsync(focused).ConfigureAwait(false);
            if (password == true)
            {
                Trace.WriteLine($"[TargetApp] '{activation.App}' has a password field focused.");
                return activation with { Outcome = TargetAppOutcome.PasswordField };
            }

            // An unreadable role confirms nothing, since it may hide a password field.
            var confirmed = password == false
                            && await atSpi.IsElementFocusedAsync(focused).ConfigureAwait(false) == true
                            && await atSpi.IsElementEditableAsync(focused).ConfigureAwait(false) == true;
            return activation with { FieldConfirmed = confirmed };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[TargetApp] Field check failed: {ex.GetType().Name}");
            return activation;
        }
    }

    private static async Task<string?> ActiveWindowIdAsync(TargetAppBackend windows, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromMilliseconds(500));
        try
        {
            return (await windows.Provider.TryGetActiveWindowAsync(budget.Token).ConfigureAwait(false))?.WindowId;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }
}
