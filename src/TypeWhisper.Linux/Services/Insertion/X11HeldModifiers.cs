using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TypeWhisper.Linux.Services.Insertion;

/// <summary>Tells whether the user is holding Shift, Ctrl, Alt or Super down on X11.</summary>
internal static partial class X11HeldModifiers
{
    private const string Lib = "libX11.so.6";

    // ShiftMask, ControlMask, Mod1Mask (Alt) and Mod4Mask (Super). The others can be locks, which never let go.
    private const uint HeldMask = 1 | 4 | 8 | 64;

    public static bool AnyHeld()
    {
        try
        {
            var display = XOpenDisplay(null);
            if (display == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                _ = XQueryPointer(display, XDefaultRootWindow(display), out _, out _, out _, out _, out _, out _, out var mask);
                return (mask & HeldMask) != 0;
            }
            finally
            {
                _ = XCloseDisplay(display);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[X11HeldModifiers] {ex.Message}");
            return false;
        }
    }

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr XOpenDisplay(string? name);

    [LibraryImport(Lib)]
    private static partial int XCloseDisplay(IntPtr display);

    [LibraryImport(Lib)]
    private static partial nuint XDefaultRootWindow(IntPtr display);

    [LibraryImport(Lib)]
    private static partial int XQueryPointer(
        IntPtr display,
        nuint window,
        out nuint root,
        out nuint child,
        out int rootX,
        out int rootY,
        out int windowX,
        out int windowY,
        out uint mask
    );
}
