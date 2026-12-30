using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace TypeWhisper.Linux.Services;

/// <summary>Shows and dismisses notices through <c>org.freedesktop.Notifications</c>.</summary>
internal static partial class DesktopNotification
{
    private const string ServiceName = "org.freedesktop.Notifications";
    internal readonly record struct Handle(string Owner, uint Id);

    private static readonly TimeSpan s_callTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Returns whether the notification daemon accepted the notice.</summary>
    public static async Task<bool> SendAsync(IProcessRunner runner, string summary, string body, string logTag) =>
        await NotifyAsync(runner, summary, body, logTag).ConfigureAwait(false) is not null;

    internal static async Task<Handle?> SendTrackedAsync(IProcessRunner runner, string summary, string body, string logTag)
    {
        // IDs are local to a daemon. Send and close on the same unique connection so a
        // new daemon that reuses the number never receives the old close request.
        var owner = await GetOwnerAsync(runner).ConfigureAwait(false);
        if (owner is null)
        {
            // Allow D-Bus activation, but request an expiry when we cannot safely close by ID.
            await NotifyAsync(runner, summary, body, logTag, expiryMs: 8000).ConfigureAwait(false);
            return null;
        }

        var reply = await NotifyAsync(runner, summary, body, logTag, owner).ConfigureAwait(false);
        return ParseId(reply) is { } id ? new Handle(owner, id) : null;
    }

    private static async Task<string?> GetOwnerAsync(IProcessRunner runner)
    {
        try
        {
            var result = await runner.RunAsync(
                "gdbus",
                [
                    "call", "--session", "--dest", "org.freedesktop.DBus", "--object-path",
                    "/org/freedesktop/DBus", "--method", "org.freedesktop.DBus.GetNameOwner", ServiceName,
                ],
                timeout: s_callTimeout
            ).ConfigureAwait(false);
            if (result.Succeeded && OwnerReply().Match(result.StandardOutput.Trim()) is { Success: true } match)
                return match.Groups[1].Value;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[DesktopNotification] Could not identify notification daemon: {ex.Message}");
        }

        return null;
    }

    [GeneratedRegex(@"\A\('(:[A-Za-z0-9_-]+(?:\.[A-Za-z0-9_-]+)+)',\)\z")]
    private static partial Regex OwnerReply();

    // Only a successful gdbus "(uint32 N,)" reply identifies a notice we can close.
    internal static uint? ParseId(string? output)
    {
        const string prefix = "(uint32 ";
        var reply = output.AsSpan().Trim();
        return reply.StartsWith(prefix, StringComparison.Ordinal)
            && reply.EndsWith(",)", StringComparison.Ordinal)
            && uint.TryParse(reply[prefix.Length..^2], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            && id != 0
            ? id
            : null;
    }

    private static async Task<string?> NotifyAsync(
        IProcessRunner runner, string summary, string body, string logTag,
        string destination = ServiceName, int expiryMs = -1
    )
    {
        try
        {
            var result = await runner
                .RunAsync(
                    "gdbus",
                    [
                        "call", "--session", "--dest", destination, "--object-path",
                        "/org/freedesktop/Notifications", "--method", "org.freedesktop.Notifications.Notify",
                        "--",
                        "TypeWhisper", "0", RecordingNotificationService.ResolveIconPath(),
                        summary,
                        body,
                        "[]", // actions
                        "{}", // hints
                        expiryMs.ToString(CultureInfo.InvariantCulture),
                    ],
                    timeout: s_callTimeout
                )
                .ConfigureAwait(false);
            if (result.Succeeded)
            {
                return result.StandardOutput;
            }

            Trace.WriteLine($"[{logTag}] Could not show the notification: {result.StandardError}");
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[{logTag}] Could not show the notification: {ex.Message}");
        }

        return null;
    }

    internal static async Task CloseAsync(IProcessRunner runner, uint id, string destination = ServiceName)
    {
        try
        {
            await runner
                .RunAsync(
                    "gdbus",
                    [
                        "call", "--session", "--dest", destination, "--object-path",
                        "/org/freedesktop/Notifications", "--method",
                        "org.freedesktop.Notifications.CloseNotification", id.ToString(CultureInfo.InvariantCulture),
                    ],
                    timeout: s_callTimeout
                )
                .ConfigureAwait(false);
        }
        catch
        {
            // best effort
        }
    }
}
