using System.Diagnostics;
using Tmds.DBus.Protocol;
using TypeWhisper.Linux.Services;
using Xunit;

namespace TypeWhisper.Linux.Tests;

/// <summary>
///     Drives the real tray probe (real gdbus, private dbus-daemon) against stand-in watchers.
///     Since Plasma 5.27 kded answers IsStatusNotifierHostRegistered=true without any tray.
/// </summary>
[Collection("TrayHostKded")]
public sealed class TrayHostKdedTests : IAsyncLifetime
{
    private const string WatcherName = "org.kde.StatusNotifierWatcher";
    private readonly string? _previousAddress = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
    private readonly string? _previousDesktop = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP");
    private readonly List<DBusConnection> _connections = [];
    private Process _daemon = null!;
    private static readonly string s_socket = Path.Join(Path.GetTempPath(), $"tw-tray-{Environment.ProcessId}.sock");
    private static readonly string s_address = "unix:path=" + s_socket;

    public Task InitializeAsync()
    {
        _daemon = Process.Start(new ProcessStartInfo("dbus-daemon",
            ["--session", "--nofork", "--print-address=1", "--address=" + s_address])
            { RedirectStandardOutput = true })!;
        Assert.False(string.IsNullOrWhiteSpace(_daemon.StandardOutput.ReadLine()));
        Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", s_address);
        Environment.SetEnvironmentVariable("XDG_CURRENT_DESKTOP", "KDE");
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", _previousAddress);
        Environment.SetEnvironmentVariable("XDG_CURRENT_DESKTOP", _previousDesktop);
        _connections.ForEach(connection => connection.Dispose());
        _daemon.Kill();
        _daemon.WaitForExit();
        _daemon.Dispose();
        File.Delete(s_socket);
        return Task.CompletedTask;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Plasma_has_a_tray_only_while_the_widget_owns_a_host_name(bool gdbus)
    {
        // A login without the widget, then a late host, a plasmashell restart and its return.
        await StartWatcherAsync(WatcherName, "org.kde.kded6");
        Assert.False(await ProbeAsync(gdbus));

        var host = await OwnAsync("org.kde.StatusNotifierHost-4321");
        Assert.True(await ProbeAsync(gdbus));

        host.Dispose();
        await WaitUntilGoneAsync("org.kde.StatusNotifierHost-4321");
        Assert.False(await ProbeAsync(gdbus));

        await OwnAsync("org.kde.StatusNotifierHost-5432");
        Assert.True(await ProbeAsync(gdbus));
    }

    [Theory]
    [InlineData("KDE", "org.kde.kded6", null, false)]
    [InlineData("KDE", "org.kde.kded5", null, false)]
    [InlineData("kubuntu:KDE", "org.kde.kded6", null, false)]
    [InlineData("KDE", "org.kde.kded6", "org.kde.StatusNotifierHost-4321", true)]
    [InlineData("KDE", "org.kde.kded6", "org.freedesktop.StatusNotifierHost-4321-1", true)]
    // XFCE reads kded's items without owning a host name.
    [InlineData("XFCE", "org.kde.kded6", null, true)]
    [InlineData(null, "org.kde.kded6", null, true)]
    // Waybar, swaybar, lxqt-panel and Quickshell own both the watcher and a host name.
    [InlineData("sway", null, "org.kde.StatusNotifierHost-4321-0", true)]
    [InlineData("LXQt", null, "org.kde.StatusNotifierHost-4321-1", true)]
    // xfce4-panel, Cinnamon, the GNOME AppIndicator extension and Astal own only the watcher.
    [InlineData("XFCE", null, null, true)]
    [InlineData("X-Cinnamon", null, null, true)]
    [InlineData("ubuntu:GNOME", null, null, true)]
    [InlineData("Hyprland", null, null, true)]
    [InlineData("KDE", null, null, true)]
    public async Task Host_name_is_required_only_from_kded_in_a_KDE_session(
        string? desktop, string? kded, string? host, bool expected)
    {
        Environment.SetEnvironmentVariable("XDG_CURRENT_DESKTOP", desktop);
        await StartWatcherAsync(kded is null ? [WatcherName] : [WatcherName, kded]);
        if (host is not null)
            await OwnAsync(host);

        Assert.Equal(expected, await ProbeAsync(gdbus: true));
        Assert.Equal(expected, await ProbeAsync(gdbus: false));
    }

    [Fact]
    public async Task Watcher_owned_by_another_process_than_kded_is_trusted()
    {
        await OwnAsync("org.kde.kded6");
        await StartWatcherAsync(WatcherName);

        Assert.True(await ProbeAsync(gdbus: true));
        Assert.True(await ProbeAsync(gdbus: false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Bus_without_a_watcher_has_no_tray(bool gdbus)
    {
        Assert.False(await ProbeAsync(gdbus));
    }

    [Fact]
    public void Watcher_is_trusted_when_its_owner_cannot_be_checked()
    {
        var runner = new FakeProcessRunner();
        runner.RespondWith((file, _) => file == "gdbus", "(<true>,)\n");
        using var tray = new TrayIconService(runner, _ => Task.FromException<bool>(new IOException()));

        Assert.True(tray.ProbeTrayAvailable());
    }

    [Fact]
    public void Registered_host_reported_by_gdbus_still_needs_confirmation_on_Plasma()
    {
        var runner = new FakeProcessRunner();
        runner.RespondWith((file, _) => file == "gdbus", "(<true>,)\n");
        using var tray = new TrayIconService(runner, _ => Task.FromResult(false));

        Assert.False(tray.ProbeTrayAvailable());
    }

    // Without gdbus the managed probe answers alone, with the same read the monitor uses.
    // Off this thread, which can be the stand-in watcher's own receive loop.
    private static async Task<bool> ProbeAsync(bool gdbus)
    {
        IProcessRunner runner = gdbus
            ? new ProcessRunner()
            : new FakeProcessRunner { Default = FakeProcessRunner.NotStarted() };
        // Given the address, because DBusAddress.Session keeps the first one the test process reads.
        using var tray = new TrayIconService(runner, stop => TrayHostMonitor.ProbeOnceAsync(s_address, stop));
        return await Task.Run(tray.ProbeTrayAvailable);
    }

    private async Task WaitUntilGoneAsync(string name)
    {
        var connection = await OwnAsync();
        var deadline = Stopwatch.StartNew();
        while ((await connection.ListServicesAsync()).Contains(name))
        {
            Assert.True(deadline.Elapsed < TimeSpan.FromSeconds(10), $"{name} is still owned.");
            await Task.Delay(10);
        }
    }

    private async Task StartWatcherAsync(params string[] names)
    {
        var connection = await OwnAsync();
        connection.AddMethodHandler(new Watcher());
        foreach (var name in names)
            await connection.RequestNameAsync(name);
    }

    private async Task<DBusConnection> OwnAsync(params string[] names)
    {
        var connection = new DBusConnection(s_address);
        _connections.Add(connection);
        await connection.ConnectAsync();
        foreach (var name in names)
            await connection.RequestNameAsync(name);
        return connection;
    }

    private sealed class Watcher : IPathMethodHandler
    {
        public string Path => "/StatusNotifierWatcher";
        public bool HandlesChildPaths => false;

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            if (context.Request.MemberAsString != "Get")
            {
                context.ReplyUnknownMethodError();
                return ValueTask.CompletedTask;
            }

            using var writer = context.CreateReplyWriter("v");
            writer.WriteVariantBool(true);
            context.Reply(writer.CreateMessage());
            return ValueTask.CompletedTask;
        }
    }
}

[CollectionDefinition("TrayHostKded", DisableParallelization = true)]
public sealed class TrayHostKdedCollection;
