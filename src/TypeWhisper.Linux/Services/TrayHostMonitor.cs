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

    internal static bool IsKdeSession =>
        Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP")?.Split(':')
            .Contains("KDE", StringComparer.OrdinalIgnoreCase) == true;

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

    internal static Task<bool> ProbeOnceAsync(CancellationToken stop) =>
        ProbeOnceAsync(DBusAddress.Session ?? throw new InvalidOperationException(), stop);

    // Startup can be blocking on the UI thread, so don't capture its context.
    internal static async Task<bool> ProbeOnceAsync(string address, CancellationToken stop)
    {
        using var connection = new DBusConnection(address);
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
            if (!await connection.CallMethodAsync(message, static (reply, _) =>
                    reply.GetBodyReader().ReadVariantValue().GetBool()).WaitOrAbandonAsync(s_timeout, stop).ConfigureAwait(false))
                return false;
        }
        catch (DBusErrorReplyException)
        {
            // No watcher currently owns the name.
            return false;
        }

        return !IsKdeSession || !await IsKdedWithoutHostAsync(connection, stop).ConfigureAwait(false);
    }

    /// <summary>
    ///     Since Plasma 5.27 kded reports a host even when no panel has a System Tray widget.
    ///     Plasma's widget owns a host name, but XFCE, Cinnamon and GNOME trays don't, so only
    ///     kded in a KDE session is held to it. When in doubt, trust the watcher.
    /// </summary>
    private static async Task<bool> IsKdedWithoutHostAsync(DBusConnection connection, CancellationToken stop)
    {
        try
        {
            var names = await connection.ListServicesAsync().WaitOrAbandonAsync(s_timeout, stop).ConfigureAwait(false);
            if (names.Any(name => name.StartsWith("org.kde.StatusNotifierHost-", StringComparison.Ordinal)
                                  || name.StartsWith("org.freedesktop.StatusNotifierHost-", StringComparison.Ordinal)))
                return false;

            var owner = await GetOwnerAsync(Watcher).ConfigureAwait(false);
            foreach (var kded in names.Where(name => name is "org.kde.kded6" or "org.kde.kded5"))
            {
                if (await GetOwnerAsync(kded).ConfigureAwait(false) == owner)
                    return true;
            }

            return false;
        }
        catch (Exception) when (!stop.IsCancellationRequested)
        {
            return false;
        }

        Task<string> GetOwnerAsync(string name)
        {
            MessageBuffer message;
            using (var writer = connection.GetMessageWriter())
            {
                writer.WriteMethodCallHeader(destination: "org.freedesktop.DBus", path: "/org/freedesktop/DBus",
                    @interface: "org.freedesktop.DBus", member: "GetNameOwner", signature: "s");
                writer.WriteString(name);
                message = writer.CreateMessage();
            }

            return connection.CallMethodAsync(message, static (reply, _) => reply.GetBodyReader().ReadString())
                .WaitOrAbandonAsync(s_timeout, stop);
        }
    }
}
