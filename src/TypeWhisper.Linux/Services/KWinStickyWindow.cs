using System.Diagnostics;
using System.Text.Json;
using Tmds.DBus.Protocol;
using TypeWhisper.Linux.Services.Hotkey.DeSetup;

namespace TypeWhisper.Linux.Services;

/// <summary>
///     Shows an XWayland window on every virtual desktop in a KDE Wayland session, where KWin
///     ignores the X11 requests of <see cref="X11StickyWindow" />. Runs a one-shot KWin script,
///     the only interface KWin offers for this. Best-effort: swallows all failures.
/// </summary>
internal static class KWinStickyWindow
{
    private const string Service = "org.kde.KWin";
    private const string ScriptingPath = "/Scripting";
    private const string ScriptingInterface = "org.kde.kwin.Scripting";

    private static readonly TimeSpan s_callTimeout = TimeSpan.FromSeconds(5);

    public static bool IsNeeded()
    {
        return WaylandSessionDetector.IsWaylandSession() && DesktopDetector.DetectId() == "kde";
    }

    public static async Task MakeStickyAsync(string title)
    {
        string? file = null;
        try
        {
            // Private, unpredictable name: KWin runs whatever this file contains.
            file = Path.GetTempFileName();
            await File.WriteAllTextAsync(file, BuildScript(Environment.ProcessId, title)).ConfigureAwait(false);

            // The file path doubles as the script's name, which unloadScript takes.
            var id = await CallAsync(ScriptingPath, ScriptingInterface, "loadScript", file, ReadInt32)
                .ConfigureAwait(false);
            try
            {
                // Replies only after the script has run, so unloading can't cut it short.
                await CallAsync($"{ScriptingPath}/Script{id}", "org.kde.kwin.Script", "run", null, static _ => true)
                    .ConfigureAwait(false);
            }
            finally
            {
                await CallAsync(ScriptingPath, ScriptingInterface, "unloadScript", file, static _ => true)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[KWinStickyWindow] Could not show the window on all desktops: {ex.Message}");
        }
        finally
        {
            TryDelete(file);
        }
    }

    internal static string BuildScript(int processId, string title)
    {
        // KWin 6 scripts can't see X11 window ids. captionNormal is the title without the "<2>"
        // that KWin adds to duplicates.
        return $"for (const w of workspace.windowList()) if (w.pid === {processId}"
            + $" && w.captionNormal === {JsonSerializer.Serialize(title)}) w.onAllDesktops = true;";
    }

    private static int ReadInt32(Message message)
    {
        return message.GetBodyReader().ReadInt32();
    }

    private static async Task<T> CallAsync<T>(
        string path,
        string @interface,
        string member,
        string? argument,
        Func<Message, T> read
    )
    {
        var session = DBusConnection.Session;
        MessageBuffer message;
        using (var writer = session.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(Service, path, @interface, member, argument is null ? null : "s");
            if (argument is not null)
            {
                writer.WriteString(argument);
            }

            message = writer.CreateMessage();
        }

        return await session.CallMethodAsync(message, (reply, _) => read(reply))
            .WaitOrAbandonAsync(s_callTimeout)
            .ConfigureAwait(false);
    }

    private static void TryDelete(string? file)
    {
        if (file is null)
        {
            return;
        }

        try
        {
            File.Delete(file);
        }
        catch
        {
            // A leftover temp file is harmless.
        }
    }
}
