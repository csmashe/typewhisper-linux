using System.Runtime.InteropServices;

namespace TypeWhisper.Linux.Services.Insertion;

/// <summary>
/// Reads the X server's current keyboard focus without requiring xdotool.
/// A separate XCB connection keeps this probe independent of Avalonia's display.
/// </summary>
internal static partial class XWaylandInputFocus
{
    private const string Library = "libxcb.so.1";
    private static int s_pending;

    internal static async Task<uint?> ReadAsync()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
            return 0;

        // A stalled X server must not block insertion or accumulate blocked workers.
        if (Interlocked.Exchange(ref s_pending, 1) != 0)
            return null;

        try
        {
            return await Task.Run(Query).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    private static uint? Query()
    {
        try
        {
            var connection = Connect(0, 0);
            if (connection == 0)
                return null;

            try
            {
                if (HasError(connection) != 0)
                    return null;
                var reply = GetInputFocusReply(connection, GetInputFocus(connection), 0);
                if (reply == 0)
                    return null;
                try
                {
                    // xcb_get_input_focus_reply_t: uint32_t focus at wire offset 8.
                    return unchecked((uint)Marshal.ReadInt32(reply, 8));
                }
                finally
                {
                    Free(reply);
                }
            }
            finally
            {
                Disconnect(connection);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return null;
        }
        finally
        {
            Volatile.Write(ref s_pending, 0);
        }
    }

    [LibraryImport(Library, EntryPoint = "xcb_connect")]
    private static partial nint Connect(nint display, nint screen);

    [LibraryImport(Library, EntryPoint = "xcb_connection_has_error")]
    private static partial int HasError(nint connection);

    [LibraryImport(Library, EntryPoint = "xcb_get_input_focus")]
    private static partial FocusCookie GetInputFocus(nint connection);

    [LibraryImport(Library, EntryPoint = "xcb_get_input_focus_reply")]
    private static partial nint GetInputFocusReply(nint connection, FocusCookie cookie, nint error);

    [LibraryImport(Library, EntryPoint = "xcb_disconnect")]
    private static partial void Disconnect(nint connection);

    [LibraryImport("libc", EntryPoint = "free")]
    private static partial void Free(nint reply);

    [StructLayout(LayoutKind.Sequential)]
    // ReSharper disable once NotAccessedPositionalProperty.Local -- XCB reads the sequence by value in xcb_get_input_focus_reply.
    private readonly record struct FocusCookie(uint Sequence);
}
