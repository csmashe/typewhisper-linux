using System.Diagnostics;

namespace TypeWhisper.Linux.Services;

/// <summary>A one-off notice through <c>org.freedesktop.Notifications</c>, left to the daemon's default timeout.</summary>
internal static class DesktopNotification
{
    private static readonly TimeSpan s_callTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Returns whether the notification daemon accepted the notice.</summary>
    public static async Task<bool> SendAsync(IProcessRunner runner, string summary, string body, string logTag)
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
                        summary,
                        body,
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

            Trace.WriteLine($"[{logTag}] Could not show the notification: {result.StandardError}");
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[{logTag}] Could not show the notification: {ex.Message}");
        }

        return false;
    }
}
