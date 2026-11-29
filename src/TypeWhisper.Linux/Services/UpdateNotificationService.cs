using System.Diagnostics;
using TypeWhisper.Linux.Services.Localization;

namespace TypeWhisper.Linux.Services;

/// <summary>
///     Announces a new release with a desktop notification, so tray-only users who never open
///     the main window still hear about it.
/// </summary>
public sealed class UpdateNotificationService(IProcessRunner runner)
{
    private static readonly TimeSpan s_callTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Returns whether the notification daemon accepted the notice.</summary>
    public async Task<bool> NotifyAsync(string version)
    {
        try
        {
            var result = await runner
                .RunAsync(
                    "gdbus",
                    [
                        "call", "--session", "--dest", "org.freedesktop.Notifications", "--object-path",
                        "/org/freedesktop/Notifications", "--method", "org.freedesktop.Notifications.Notify",
                        "--",
                        "TypeWhisper", "0", RecordingNotificationService.ResolveIconPath(),
                        Loc.Instance.GetString("Update.NotificationSummary", version),
                        Loc.Instance["Update.NotificationBody"],
                        "[]", // actions
                        "{}", // hints
                        "-1", // expire_timeout: daemon default
                    ],
                    timeout: s_callTimeout
                )
                .ConfigureAwait(false);
            if (result.Succeeded)
            {
                return true;
            }

            Trace.WriteLine($"[UpdateNotification] Could not show the update notification: {result.StandardError}");
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[UpdateNotification] Could not show the update notification: {ex.Message}");
        }

        return false;
    }
}
