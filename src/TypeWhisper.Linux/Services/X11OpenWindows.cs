using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;

namespace TypeWhisper.Linux.Services;

/// <summary>
///     Takes every window of the app off the screen without the UI thread. GNOME stops XWayland
///     within 20 to 70 ms of SIGTERM; a window still mapped then makes gnome-shell hang for 6 seconds and crash.
///     <c>Hide()</c> is too late when the UI thread is busy or a text box saves on losing the focus.
/// </summary>
internal static partial class X11OpenWindows
{
    private const string Lib = "libX11.so.6";

    private static readonly TimeSpan s_repeatInterval = TimeSpan.FromMilliseconds(5);

    // Dropdowns and menus are windows of their own here.
    private static readonly ConcurrentDictionary<WindowBase, nint> s_windows = new();

    internal static ICollection<WindowBase> Visible => s_windows.Keys;

    /// <summary>Call before the first window opens.</summary>
    public static void Register() =>
        // Changes before the window is mapped.
        Visual.IsVisibleProperty.Changed.AddClassHandler<WindowBase>((window, e) =>
        {
            if (e.GetNewValue<bool>())
            {
                s_windows[window] = window.TryGetPlatformHandle()?.Handle ?? 0;
            }
            else
            {
                s_windows.TryRemove(window, out _);
            }
        });

    /// <summary>
    ///     Runs the same calls once without a window. The first time takes several milliseconds longer,
    ///     which can be too late at a logout.
    /// </summary>
    public static void WarmUp() => Task.Run(() =>
    {
        _ = s_windows.Values;
        Unmap([[0]]);
    });

    /// <summary>Returns once the X server has handled the request. Any thread; never throws.</summary>
    public static void UnmapAll() => Unmap([s_windows.Values]);

    /// <summary>
    ///     Repeats <see cref="UnmapAll" /> in the background until <paramref name="isDone" />. The window
    ///     manager can map a window that was just being shown after the first pass.
    /// </summary>
    public static void KeepUnmapping(Func<bool> isDone) =>
        new Thread(() => Unmap(PassesUntil(isDone))) { IsBackground = true, Name = "X11 unmap" }.Start();

    private static IEnumerable<ICollection<nint>> PassesUntil(Func<bool> isDone)
    {
        while (!isDone())
        {
            yield return s_windows.Values;
            Thread.Sleep(s_repeatInterval);
        }
    }

    private static void Unmap(IEnumerable<ICollection<nint>> passes)
    {
        try
        {
            var display = X11StickyWindow.XOpenDisplay(null);
            if (display == 0)
            {
                return;
            }

            foreach (var windows in passes)
            {
                // A window that is gone only causes an X error, which Avalonia's handler ignores.
                foreach (var window in windows)
                {
                    _ = XUnmapWindow(display, window);
                }

                _ = XSync(display, false);
            }

            _ = X11StickyWindow.XCloseDisplay(display);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[X11OpenWindows] Unmap failed: {ex.Message}");
        }
    }

    [LibraryImport(Lib)]
    private static partial int XUnmapWindow(IntPtr display, nint window);

    [LibraryImport(Lib)]
    private static partial int XSync(IntPtr display, [MarshalAs(UnmanagedType.Bool)] bool discard);
}
