namespace TypeWhisper.Linux.Services.ActiveWindow;

/// <summary>
///     An active-window provider that can find and bring forward another app's window, so a profile can send its
///     dictation there. Window IDs are the ones the provider's snapshots report.
/// </summary>
internal interface IAppWindowLocator
{
    /// <summary>The ID of the app's window to bring forward, the front-most one where the backend knows it; null when it has none.</summary>
    Task<string?> TryFindAppWindowAsync(TargetAppMatcher app, CancellationToken ct);

    /// <summary>Returns false when the window could not be activated; never throws.</summary>
    Task<bool> TryActivateAppWindowAsync(string windowId, CancellationToken ct);
}
