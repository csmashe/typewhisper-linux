using System.Diagnostics;
using Xunit;

namespace TypeWhisper.Linux.Tests;

internal sealed class DBusDaemonFactAttribute : FactAttribute
{
    public DBusDaemonFactAttribute()
    {
        if (PrivateBus.FindDaemon() is null)
        {
            Skip = "dbus-daemon is not installed.";
        }
    }
}

internal sealed class PrivateBus : IDisposable
{
    private readonly Process _daemon;

    private PrivateBus(Process daemon, string address)
    {
        _daemon = daemon;
        Address = address;
    }

    public string Address { get; }

    public static string? FindDaemon()
    {
        return (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => Path.Join(directory, "dbus-daemon"))
            .FirstOrDefault(File.Exists);
    }

    public static PrivateBus Start()
    {
        var startInfo = new ProcessStartInfo(FindDaemon() ?? "dbus-daemon")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        foreach (var argument in new[] { "--session", "--nofork", "--print-address=1", "--address=unix:tmpdir=/tmp" })
        {
            startInfo.ArgumentList.Add(argument);
        }

        var daemon = Process.Start(startInfo)
            ?? throw new InvalidOperationException("dbus-daemon did not start.");
        var address = daemon.StandardOutput.ReadLine();
        // ReSharper disable once InvertIf -- the failure path stays a guard clause ahead of the normal return
        if (string.IsNullOrWhiteSpace(address))
        {
            daemon.Kill();
            throw new InvalidOperationException("dbus-daemon printed no address.");
        }

        return new PrivateBus(daemon, address.Trim());
    }

    public void Dispose()
    {
        try
        {
            _daemon.Kill();
            _daemon.WaitForExit();
        }
        catch (InvalidOperationException)
        {
            // Already exited.
        }

        _daemon.Dispose();
    }
}
