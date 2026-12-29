using System.Diagnostics;
using System.Text.Json;
using Tmds.DBus.Protocol;

namespace TypeWhisper.Linux.Services.ActiveWindow;

/// <param name="Visible">Not minimized, and on the current desktop and Activity.</param>
internal sealed record KWinWindow(string Id, int Pid, string? WindowClass, string? Name, bool Visible);

/// <summary>
///     Lists KWin's windows front to back. kdotool lists them in the order they were opened, so this runs a
///     short KWin script that reports the stacking order back over D-Bus.
/// </summary>
internal static class KWinWindowList
{
    private const string Service = "org.kde.KWin";
    private const string ScriptingPath = "/Scripting";
    private const string ScriptingInterface = "org.kde.kwin.Scripting";
    private const string ReportPath = "/com/typewhisper/KWinWindowList";
    private const string ReportInterface = "com.typewhisper.KWinWindowList";
    private const string ReportMember = "Report";

    // Leaves the caller time to search with kdotool instead.
    private static readonly TimeSpan s_timeout = TimeSpan.FromMilliseconds(700);

    private static readonly MessageValueReader<int> s_readInt32 = static (message, _) => message.GetBodyReader().ReadInt32();

    /// <summary>Null when KWin didn't report its windows, which KWin 5 can't.</summary>
    public static async Task<IReadOnlyList<KWinWindow>?> TryGetFrontToBackAsync(CancellationToken ct)
    {
        var address = DBusAddress.Session;
        if (address is null)
        {
            return null;
        }

        var plugin = $"typewhisper-windows-{Guid.NewGuid():N}";
        var scriptPath = Path.Join(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? Path.GetTempPath(), plugin + ".js");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(s_timeout);
        try
        {
            using var connection = new DBusConnection(address);
            await connection.ConnectAsync().AsTask().WaitOrAbandonAsync(budget.Token).ConfigureAwait(false);
            var report = new ReportHandler();
            connection.AddMethodHandler(report);
            await File.WriteAllTextAsync(scriptPath, Script(connection.UniqueName!), budget.Token).ConfigureAwait(false);

            try
            {
                var scriptId = await connection
                    .CallMethodAsync(ScriptingCall(connection, "loadScript", scriptPath, plugin), s_readInt32)
                    .WaitOrAbandonAsync(budget.Token)
                    .ConfigureAwait(false);
                await connection
                    .CallMethodAsync(RunCall(connection, scriptId))
                    .WaitOrAbandonAsync(budget.Token)
                    .ConfigureAwait(false);
                return Parse(await report.Windows.WaitAsync(budget.Token).ConfigureAwait(false));
            }
            finally
            {
                await TryUnloadAsync(connection, plugin).ConfigureAwait(false);
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            TryDelete(scriptPath);
        }
    }

    private static string Script(string busName)
    {
        // stackingOrder runs back to front. Without it (KWin 5) the script fails and nothing is reported.
        return $$"""
            const desktop = w => workspace.currentDesktopForScreen ? workspace.currentDesktopForScreen(w.output) : workspace.currentDesktop;
            const windows = workspace.stackingOrder
                .filter(w => (w.normalWindow || w.dialog) && !w.deleted)
                .map(w => ({
                    Id: String(w.internalId), Pid: w.pid, WindowClass: String(w.resourceClass), Name: String(w.resourceName),
                    Visible: !w.minimized
                        && (w.onAllDesktops || w.desktops.some(d => d.id === desktop(w).id))
                        && (w.activities.length === 0 || w.activities.includes(workspace.currentActivity))
                }))
                .reverse();
            callDBus("{{busName}}", "{{ReportPath}}", "{{ReportInterface}}", "{{ReportMember}}", JSON.stringify(windows));
            """;
    }

    internal static IReadOnlyList<KWinWindow>? Parse(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<KWinWindow>>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // KWin keeps a script loaded until told otherwise, also after a timeout.
    private static async Task TryUnloadAsync(DBusConnection connection, string plugin)
    {
        try
        {
            await connection
                .CallMethodAsync(ScriptingCall(connection, "unloadScript", plugin))
                .WaitOrAbandonAsync(s_timeout)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[KWinWindowList] Unload failed: {ex.GetType().Name}");
        }
    }

    private static MessageBuffer ScriptingCall(DBusConnection connection, string member, params string[] arguments)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: Service,
            path: ScriptingPath,
            @interface: ScriptingInterface,
            signature: new string('s', arguments.Length),
            member: member
        );
        foreach (var argument in arguments)
        {
            writer.WriteString(argument);
        }

        return writer.CreateMessage();
    }

    private static MessageBuffer RunCall(DBusConnection connection, int scriptId)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: Service,
            path: $"{ScriptingPath}/Script{scriptId}",
            @interface: "org.kde.kwin.Script",
            member: "run"
        );
        return writer.CreateMessage();
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The runtime folder is emptied at logout.
        }
    }

    private sealed class ReportHandler : IPathMethodHandler
    {
        private readonly TaskCompletionSource<string> _windows = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<string> Windows => _windows.Task;
        public string Path => ReportPath;
        public bool HandlesChildPaths => false;

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            if (context.Request is not { InterfaceAsString: ReportInterface, MemberAsString: ReportMember, SignatureAsString: "s" })
            {
                context.ReplyUnknownMethodError();
                return ValueTask.CompletedTask;
            }

            _windows.TrySetResult(context.Request.GetBodyReader().ReadString());
            // ReSharper disable once InvertIf -- inverting it would only duplicate the return
            if (!context.NoReplyExpected)
            {
                using var writer = context.CreateReplyWriter(null);
                context.Reply(writer.CreateMessage());
            }

            return ValueTask.CompletedTask;
        }
    }
}
