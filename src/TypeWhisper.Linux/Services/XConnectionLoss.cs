using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace TypeWhisper.Linux.Services;

/// <summary>
///     Ends the process when the X server goes away, as at most logouts, after a short clean-up.
///     Xlib's own handler calls <c>exit</c>, which skips the clean-up and can deadlock with a thread
///     that is drawing, leaving the process running without a screen.
/// </summary>
internal static unsafe partial class XConnectionLoss
{
    private const string Lib = "libX11.so.6";

    // The status Xlib's own handler exits with.
    private const int ExitStatus = 1;

    private static readonly TimeSpan s_cleanUpLimit = TimeSpan.FromSeconds(5);
    private static Action? s_cleanUp;
    private static int s_state;

    // Moves once, from waiting to one of the others, so a clean-up either runs to its end or never starts.
    private const int Waiting = 0;
    private const int CleaningUp = 1;
    internal const int Ended = 2;

    /// <summary>What to do before the process ends. Until it is set, the process just ends.</summary>
    /// <remarks>It must not use X or wait for the UI thread, which is usually stuck in the handler.</remarks>
    public static void SetCleanUp(Action cleanUp) => Volatile.Write(ref s_cleanUp, cleanUp);

    public static void Install()
    {
        try
        {
            XSetIOErrorHandler((nint)(delegate* unmanaged[Cdecl]<nint, int>)&OnConnectionLost);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[XConnectionLoss] Install failed: {ex.Message}");
        }
    }

    /// <summary>
    ///     Call when the UI has ended. Waits for a clean-up in progress, which ends the process; later
    ///     losses end it at once, because managed code may no longer run while the runtime shuts down.
    /// </summary>
    public static void EndCleanUp()
    {
        ClaimExit();
        try
        {
            // _exit takes the display pointer as its status; only its low byte counts.
            XSetIOErrorHandler(NativeLibrary.GetExport(NativeLibrary.Load("libc.so.6"), "_exit"));
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[XConnectionLoss] Uninstall failed: {ex.Message}");
        }
    }

    /// <summary>
    ///     Call right before ending the process another way: no clean-up starts after this. Never returns
    ///     when one is running, because that ends the process itself, within its limit.
    /// </summary>
    public static void ClaimExit()
    {
        if (Interlocked.CompareExchange(ref s_state, Ended, Waiting) == CleaningUp)
        {
            Thread.Sleep(Timeout.Infinite);
        }
    }

    // Xlib calls exit when this returns, so it never does. Several threads can lose their connection at once.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnConnectionLost(nint display)
    {
        Handle(ref s_state, Volatile.Read(ref s_cleanUp), s_cleanUpLimit, () => SigtermShutdown.ExitImmediately(ExitStatus));
        return 0;
    }

    // The calling thread holds an Xlib lock and only keeps the time, so a clean-up that hangs cannot
    // keep the process alive.
    internal static void Handle(ref int state, Action? cleanUp, TimeSpan limit, Action exit)
    {
        try
        {
            switch (Interlocked.CompareExchange(ref state, CleaningUp, Waiting))
            {
                case Ended:
                    return;
                case Waiting:
                    new Thread(() =>
                    {
                        try
                        {
                            cleanUp?.Invoke();
                        }
                        catch
                        {
                            // The process ends either way.
                        }

                        exit();
                    }) { IsBackground = true, Name = "X connection loss" }.Start();
                    break;
            }

            Thread.Sleep(limit);
        }
        finally
        {
            exit();
        }
    }

    [LibraryImport(Lib)]
    private static partial void XSetIOErrorHandler(nint handler);
}
