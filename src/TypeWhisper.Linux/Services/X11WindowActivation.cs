using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TypeWhisper.Linux.Services;

/// <summary>
///     Brings an X11/XWayland toplevel to the front using the current server time. Avalonia's
///     <c>Activate()</c> sends the time of the app's own last input, which Mutter refuses as
///     focus stealing once the user has acted in another app. Use only for direct user actions.
///     Best-effort: swallows all failures.
/// </summary>
internal static partial class X11WindowActivation
{
    private const string Lib = "libX11.so.6";
    private const nint PropertyChangeMask = 1 << 22;
    private const long SourceApplication = 1;

    // XEvent is a union; 192 bytes covers its largest member on LP64.
    private const int XEventSize = 192;

    // XPropertyEvent.time on LP64 (see <X11/Xlib.h>).
    private const int OffPropertyTime = 48;

    public static void BringToFront(nuint window)
    {
        if (window == 0)
        {
            return;
        }

        try
        {
            var display = X11StickyWindow.XOpenDisplay(null);
            if (display == IntPtr.Zero)
            {
                return;
            }

            try
            {
                var root = X11StickyWindow.XRootWindow(display, X11StickyWindow.XDefaultScreen(display));
                var activeWindow = X11StickyWindow.XInternAtom(display, "_NET_ACTIVE_WINDOW", false);
                X11StickyWindow.SendRootMessage(
                    display, root, window, activeWindow, SourceApplication, GetServerTime(display, root), 0, 0);
            }
            finally
            {
                // Also flushes the request and destroys the window GetServerTime created.
                _ = X11StickyWindow.XCloseDisplay(display);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[X11WindowActivation] BringToFront failed: {ex.Message}");
        }
    }

    /// <summary>X11 has no "get time" request; the server stamps the event for a property change.</summary>
    private static long GetServerTime(IntPtr display, nuint root)
    {
        var window = XCreateSimpleWindow(display, root, -100, -100, 1, 1, 0, 0, 0);
        _ = XSelectInput(display, window, PropertyChangeMask);
        _ = XStoreName(display, window, "TypeWhisper");

        var ev = Marshal.AllocHGlobal(XEventSize);
        try
        {
            _ = XWindowEvent(display, window, PropertyChangeMask, ev);
            return Marshal.ReadInt64(ev, OffPropertyTime);
        }
        finally
        {
            Marshal.FreeHGlobal(ev);
        }
    }

    [LibraryImport(Lib)]
    private static partial nuint XCreateSimpleWindow(
        IntPtr display,
        nuint parent,
        int x,
        int y,
        uint width,
        uint height,
        uint borderWidth,
        nuint border,
        nuint background
    );

    [LibraryImport(Lib)]
    private static partial int XSelectInput(IntPtr display, nuint window, nint eventMask);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int XStoreName(IntPtr display, nuint window, string name);

    [LibraryImport(Lib)]
    private static partial int XWindowEvent(IntPtr display, nuint window, nint eventMask, IntPtr eventReturn);
}
