using TypeWhisper.Linux.Services.Localization;

namespace TypeWhisper.Linux.Services;

/// <summary>
///     Announces a new release with a desktop notification, so tray-only users who never open
///     the main window still hear about it.
/// </summary>
public sealed class UpdateNotificationService(IProcessRunner runner)
{
    /// <summary>Returns whether the notification daemon accepted the notice.</summary>
    public Task<bool> NotifyAsync(string version)
    {
        return DesktopNotification.SendAsync(
            runner,
            Loc.Instance.GetString("Update.NotificationSummary", version),
            Loc.Instance["Update.NotificationBody"],
            "UpdateNotification"
        );
    }
}
