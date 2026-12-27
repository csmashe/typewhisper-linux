using Tmds.DBus.Protocol;

namespace TypeWhisper.Linux.Services;

/// <summary>Follows the watcher across panel restarts and host changes under a single watcher.</summary>
internal static class TrayHostMonitor
{
    private const string Watcher = "org.kde.StatusNotifierWatcher";
    private const string Path = "/StatusNotifierWatcher";
    private const string Properties = "org.freedesktop.DBus.Properties";
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan s_recheck = TimeSpan.FromSeconds(4);

    internal static async Task RunAsync(TrayIconService tray, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await WatchAsync(tray, stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                // Re-register after a bus disconnect. Fall back to the existing
                // bounded probe on desktops where signal subscriptions fail.
                if (stop.IsCancellationRequested)
                    return;
                tray.RecheckAvailability();
                await Task.Delay(s_recheck, stop);
            }
        }
    }

    // Startup can be blocking on the UI thread, so don't capture its context.
    internal static async Task<bool> ProbeOnceAsync(CancellationToken stop)
    {
        using var connection = new DBusConnection(DBusAddress.Session ?? throw new InvalidOperationException());
        await connection.ConnectAsync().AsTask().WaitOrAbandonAsync(stop).ConfigureAwait(false);
        return await ReadHostAsync(connection, stop).ConfigureAwait(false);
    }

    private static async Task WatchAsync(TrayIconService tray, CancellationToken stop)
    {
        // A dedicated connection drops all matches and outstanding calls on timeout or shutdown.
        using var connection = new DBusConnection(DBusAddress.Session ?? throw new InvalidOperationException());
        await connection.ConnectAsync().AsTask().WaitOrAbandonAsync(s_timeout, stop);
        using var changed = new SemaphoreSlim(0, 1);

        MatchRule[] rules =
        [
            new() { Type = MessageType.Signal, Sender = "org.freedesktop.DBus",
                Interface = "org.freedesktop.DBus", Member = "NameOwnerChanged", Arg0 = Watcher },
            new() { Type = MessageType.Signal, Sender = Watcher, Interface = Watcher,
                Path = Path, Member = "StatusNotifierHostRegistered" },
            new() { Type = MessageType.Signal, Sender = Watcher, Interface = Watcher,
                Path = Path, Member = "StatusNotifierHostUnregistered" },
            new() { Type = MessageType.Signal, Sender = Watcher, Interface = Properties,
                Path = Path, Member = "PropertiesChanged", Arg0 = Watcher },
        ];
        foreach (var rule in rules)
            await connection.AddMatchAsync(rule, Wake, emitOnCapturedContext: false, state: changed)
                .AsTask().WaitOrAbandonAsync(s_timeout, stop);

        // Some panels never send an unregister signal. A periodic property read
        // on this connection also detects those losses without spawning processes.
        await tray.MonitorHostAsync(ct => ReadHostAsync(connection, ct), ct => changed.WaitAsync(s_recheck, ct), stop);
    }

    private static void Wake(Notification notification)
    {
        // Coalesce a burst of signals. The callback can race shutdown.
        try { ((SemaphoreSlim)notification.State!).Release(); }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    private static async Task<bool> ReadHostAsync(DBusConnection connection, CancellationToken stop)
    {
        MessageBuffer message;
        using (var writer = connection.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(destination: Watcher, path: Path, @interface: Properties,
                member: "Get", signature: "ss", flags: MessageFlags.NoAutoStart);
            writer.WriteString(Watcher);
            writer.WriteString("IsStatusNotifierHostRegistered");
            message = writer.CreateMessage();
        }

        try
        {
            return await connection.CallMethodAsync(message, static (reply, _) =>
                reply.GetBodyReader().ReadVariantValue().GetBool()).WaitOrAbandonAsync(s_timeout, stop).ConfigureAwait(false);
        }
        catch (DBusErrorReplyException)
        {
            // No watcher currently owns the name.
            return false;
        }
    }
}
