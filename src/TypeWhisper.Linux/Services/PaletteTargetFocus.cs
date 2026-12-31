using System.Diagnostics;
using TypeWhisper.Core.Models;

namespace TypeWhisper.Linux.Services;

/// <summary>
///     Brings the focus back to the window a palette was opened from, and tells whether that
///     window still has it.
/// </summary>
internal sealed class PaletteTargetFocus(
    Func<string?> activeWindowIdProvider,
    Func<CancellationToken, Task<ActiveWindowSnapshot?>> activeWindowSnapshotProvider,
    Func<ActiveWindowSnapshot, CancellationToken, Task<bool>> activateWindowAsync,
    Func<TimeSpan, CancellationToken, Task> delay,
    string ownProcessName
)
{
    private const int FocusRestorePollAttempts = 11;
    private const int FocusCheckAttempts = 4;
    private static readonly TimeSpan s_focusRestorePollInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan s_focusRestoreTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan s_focusCheckTimeout = TimeSpan.FromSeconds(1);

    private readonly string _ownProcessName = ProcessNameNormalizer.Normalize(ownProcessName);

    public PaletteTargetFocus(ActiveWindowService activeWindow)
        : this(
            activeWindow.GetActiveWindowId,
            activeWindow.GetActiveWindowSnapshotAsync,
            activeWindow.TryActivateSnapshotWindowAsync,
            Task.Delay,
            RecentTranscriptionsService.CurrentProcessName()
        )
    {
    }

    /// <summary>
    ///     Call while the palette is open and focused. When it closes, KWin gives the focus to any
    ///     window on the palette's monitor, which then looks like an app switch by the user. With the
    ///     target already active KWin has nothing to choose. No-op where the compositor can't activate windows.
    /// </summary>
    public async Task ActivateAsync(ActiveWindowSnapshot? target)
    {
        if (target is null)
        {
            return;
        }

        using var timeout = new CancellationTokenSource(s_focusRestoreTimeout);
        await TryActivateTargetAsync(target, timeout.Token);
    }

    /// <summary>
    ///     For <see cref="TextInsertionRequest.TargetStillFocused" />. On X11 insertion re-activates
    ///     <paramref name="x11WindowId" /> first. Null when there is nothing to compare with.
    /// </summary>
    public Func<Task<bool>>? StillFocusedCheck(string? x11WindowId, ActiveWindowSnapshot? target)
    {
        if (!string.IsNullOrWhiteSpace(x11WindowId))
        {
            return () => Task.FromResult(activeWindowIdProvider() is not { } activeId || activeId == x11WindowId);
        }

        return target is null ? null : () => IsFocusedAsync(target);
    }

    // KWin can report no active window for a moment although the target keeps the focus, so only another
    // window is a switch at once. A focus that stays unreadable counts as lost: the text is then copied
    // instead of sent to an unknown app.
    private async Task<bool> IsFocusedAsync(ActiveWindowSnapshot target)
    {
        try
        {
            using var timeout = new CancellationTokenSource(s_focusCheckTimeout);
            for (var attempt = 1; ; attempt++)
            {
                var current = await activeWindowSnapshotProvider(timeout.Token);
                var readable = string.Equals(target.Source, current?.Source, StringComparison.OrdinalIgnoreCase);
                if (readable || attempt == FocusCheckAttempts)
                {
                    return MatchesTargetIdentity(target, current);
                }

                await delay(s_focusRestorePollInterval, timeout.Token);
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[PaletteTargetFocus] Focus check failed: {ex.GetType().Name}");
            return false;
        }
    }

    public async Task<bool> WaitForRestorationAsync(ActiveWindowSnapshot target)
    {
        using var timeout = new CancellationTokenSource(s_focusRestoreTimeout);
        for (var attempt = 0; attempt < FocusRestorePollAttempts; attempt++)
        {
            ActiveWindowSnapshot? current;
            try
            {
                current = await activeWindowSnapshotProvider(timeout.Token);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception ex)
            {
                Trace.WriteLine(
                    $"[PaletteTargetFocus] Focus verification failed: {ex.Message}"
                );
                current = null;
            }

            if (MatchesTargetIdentity(target, current))
            {
                return true;
            }

            if (attempt == FocusRestorePollAttempts - 1 || timeout.IsCancellationRequested)
            {
                break;
            }

            // Backs up ActivateAsync: KWin hands focus to another TypeWhisper window when the
            // palette closes, or to no window when the palette sat alone on its monitor, so ask
            // the compositor for the captured window back; the next poll still has to confirm it.
            // Focus the user moved to a different app is left alone. No-window or other-provider
            // readings (on Wayland an xdotool fallback reports stale XWayland focus) only count on
            // the first poll, which starts as the palette closes, leaving little time for an app
            // switch to be overridden.
            var compositorFocus =
                current is not null
                && string.Equals(current.Source, target.Source, StringComparison.OrdinalIgnoreCase);
            if (compositorFocus ? IsOwnWindow(current) : attempt == 0)
            {
                await TryActivateTargetAsync(target, timeout.Token);
            }

            try
            {
                await delay(s_focusRestorePollInterval, timeout.Token);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                break;
            }
        }

        return false;
    }

    private async Task TryActivateTargetAsync(
        ActiveWindowSnapshot target,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await activateWindowAsync(target, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine(
                $"[PaletteTargetFocus] Focus restore failed: {ex.Message}"
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private bool IsOwnWindow(ActiveWindowSnapshot? snapshot)
    {
        return snapshot is not null
               && string.Equals(
                   ProcessNameNormalizer.Normalize(snapshot.ProcessName ?? snapshot.AppId),
                   _ownProcessName,
                   StringComparison.OrdinalIgnoreCase
               );
    }

    private static bool MatchesTargetIdentity(
        ActiveWindowSnapshot target,
        ActiveWindowSnapshot? current
    )
    {
        if (current is null)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(target.WindowId))
        {
            return string.Equals(target.WindowId, current.WindowId, StringComparison.Ordinal)
                   && string.Equals(target.Source, current.Source, StringComparison.OrdinalIgnoreCase);
        }

        if (
            string.IsNullOrWhiteSpace(target.Title)
            || !string.Equals(target.Title, current.Title, StringComparison.Ordinal)
        )
        {
            return false;
        }

        var hasAppIdentity = false;
        if (!string.IsNullOrWhiteSpace(target.AppId))
        {
            hasAppIdentity = true;
            if (!string.Equals(target.AppId, current.AppId, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        // ReSharper disable once InvertIf -- kept symmetrical with the identical AppId block above.
        if (!string.IsNullOrWhiteSpace(target.ProcessName))
        {
            hasAppIdentity = true;
            if (
                !string.Equals(
                    target.ProcessName,
                    current.ProcessName,
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                return false;
            }
        }

        return hasAppIdentity;
    }
}
