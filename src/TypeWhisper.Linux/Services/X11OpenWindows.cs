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
    private static readonly TimeSpan s_restDelay = TimeSpan.FromMilliseconds(500);

    // Dropdowns and menus are windows of their own here.
    private static readonly ConcurrentDictionary<WindowBase, OpenWindow> s_windows = new();

    // Opened at startup and never closed: opening it at the logout can take 25 ms on a busy machine.
    private static readonly Lazy<nint> s_display = new(() => X11StickyWindow.XOpenDisplay(null));

    private static readonly Lazy<Task> s_unmapping = new(StartThread);

    internal static ICollection<WindowBase> Visible => s_windows.Keys;

    /// <summary>Call before the first window opens.</summary>
    public static void Register() =>
        // Changes before the window is mapped.
        Visual.IsVisibleProperty.Changed.AddClassHandler<WindowBase>((window, e) =>
        {
            if (e.GetNewValue<bool>())
            {
                s_windows[window] = new OpenWindow(
                    window.TryGetPlatformHandle()?.Handle ?? 0,
                    window is Window { ShowActivated: true }
                );
            }
            else
            {
                s_windows.TryRemove(window, out _);
            }
        });

    /// <summary>
    ///     Connects to the X server and runs the same calls once without a window. The first time takes
    ///     several milliseconds longer, which can be too late at a logout.
    /// </summary>
    public static void WarmUp() => Task.Run(() =>
    {
        _ = ToUnmap(s_restDelay).ToArray();
        Unmap([[default]]);
    });

    /// <summary>
    ///     Starts unmapping on a thread of its own; only the first call does. It repeats until the app closes
    ///     its windows, because the window manager can map a window that was just being shown after the first
    ///     pass. The task ends once the X server has handled the first pass; it never fails.
    /// </summary>
    public static Task StartUnmapping() => s_unmapping.Value;

    /// <summary>
    ///     The windows that can have the focus come first. gnome-shell asks XWayland for the time on every
    ///     unmap, so each further window makes it more likely to hang. It drops one that never had the
    ///     focus without asking, even after XWayland is gone.
    /// </summary>
    internal static IEnumerable<KeyValuePair<WindowBase, OpenWindow>> ToUnmap(TimeSpan elapsed) =>
        s_windows.Where(entry => elapsed >= s_restDelay || entry.Value.TakesFocus);

    private static Task StartThread()
    {
        var firstPass = new TaskCompletionSource();
        new Thread(() =>
        {
            Unmap(PassesUntilClose(firstPass));
            firstPass.TrySetResult();
        }) { IsBackground = true, Name = "X11 unmap" }.Start();
        return firstPass.Task;
    }

    private static IEnumerable<IEnumerable<KeyValuePair<WindowBase, OpenWindow>>> PassesUntilClose(
        TaskCompletionSource firstPass
    )
    {
        var start = Stopwatch.GetTimestamp();
        while (!App.ClosePermitted)
        {
            yield return ToUnmap(Stopwatch.GetElapsedTime(start));
            firstPass.TrySetResult();
            Thread.Sleep(s_repeatInterval);
        }
    }

    private static void Unmap(IEnumerable<IEnumerable<KeyValuePair<WindowBase, OpenWindow>>> passes)
    {
        try
        {
            var display = s_display.Value;
            if (display == 0)
            {
                return;
            }

            foreach (var windows in passes)
            {
                // A window that is gone only causes an X error, which Avalonia's handler ignores.
                foreach (var (_, window) in windows)
                {
                    _ = XUnmapWindow(display, window.Handle);
                }

                _ = XSync(display, false);
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[X11OpenWindows] Unmap failed: {ex.Message}");
        }
    }

    // Read when the window opens: its properties belong to the UI thread.
    internal readonly record struct OpenWindow(nint Handle, bool TakesFocus);

    [LibraryImport(Lib)]
    private static partial int XUnmapWindow(IntPtr display, nint window);

    [LibraryImport(Lib)]
    private static partial int XSync(IntPtr display, [MarshalAs(UnmanagedType.Bool)] bool discard);
}
