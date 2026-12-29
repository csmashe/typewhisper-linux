namespace TypeWhisper.Linux.Services.ActiveWindow;

public enum FocusedField
{
    /// <summary>The app exposes nothing to accessibility tools, or reports no focused element.</summary>
    NotFound,
    /// <summary>An editable element that is not a password field.</summary>
    Editable,
    /// <summary>An element that is neither editable nor a password field.</summary>
    NotEditable,
    Password,
    /// <summary>The app exposes its elements, but the focused one couldn't be checked, so it may be a password field.</summary>
    Unchecked,
}

/// <summary>Asks a window which kind of element has the focus there, at the moment of the call.</summary>
public interface IFocusedFieldProbe
{
    /// <summary>Never throws except when <paramref name="ct" /> is canceled.</summary>
    /// <param name="processId">The window's process; null when unknown.</param>
    /// <param name="windowTitle">Finds the app when its bus connection has another process, as in Flatpak.</param>
    /// <param name="waitForFocus">Asks again for a moment while no editable field has the focus; otherwise asks once.</param>
    /// <param name="ct">Cancels the check.</param>
    Task<FocusedField> CheckAsync(int? processId, string? windowTitle, bool waitForFocus, CancellationToken ct);
}
