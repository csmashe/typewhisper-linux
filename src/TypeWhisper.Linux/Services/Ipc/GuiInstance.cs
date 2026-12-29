using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using TypeWhisper.Linux.Cli;
using TypeWhisper.Linux.Cli.Commands;

namespace TypeWhisper.Linux.Services.Ipc;

/// <summary>
/// The GUI owns this lock independently of the control socket, from before startup
/// mutations through process exit. A single byte indicates when to attempt a handoff.
/// Only the kernel lock grants ownership, even if a crash leaves a ready byte behind.
/// </summary>
internal sealed class GuiInstance : IDisposable
{
    internal const string LockFileName = ".typewhisper-gui.lock";
    private const byte Ready = (byte)'R';
    private const byte Closing = (byte)'C';
    private static readonly TimeSpan s_startupTimeout = TimeSpan.FromSeconds(30);
    private readonly string _socketPath;
    private readonly string _lockPath;
    private readonly SafeFileHandle _handle;

    internal GuiInstance(string socketPath, string dataDirectory)
    {
        _socketPath = socketPath;
        // Launchers may have different runtime directories for the same profile.
        // Keep the shared lock beside the restore lock, outside the resettable Runtime folder.
        _lockPath = Path.Join(dataDirectory, LockFileName);
        _handle = ControlSocketOwnership.OpenLockFile(_lockPath);
    }

    /// <summary>Returns a handoff exit code, or null when this process should start the GUI.</summary>
    internal int? ForwardOrStart(CliAction action, CancellationToken cancellationToken = default)
    {
        var waiting = Stopwatch.StartNew();
        while (!ControlSocketOwnership.TryLock(_handle, _lockPath))
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (ReadState())
            {
                case Ready:
                    int? exitCode;
                    try
                    {
                        exitCode = TryForward(_socketPath, action);
                    }
                    catch (IOException) when (ReadState() == Closing)
                    {
                        // A socket can disappear between the readiness check and the reply.
                        continue;
                    }

                    if (ReadState() != Ready)
                        continue;
                    if (exitCode is not null)
                        return exitCode;

                    // A ready instance whose socket is gone may have crashed. Only
                    // take over if its lock is gone too. Otherwise IPC is unavailable.
                    if (ControlSocketOwnership.TryLock(_handle, _lockPath))
                        return Start();
                    if (ReadState() == Ready)
                        throw new IOException("The running instance has no control socket.");
                    continue;

                case Closing:
                    // A slow engine can hold teardown indefinitely. The next owner's
                    // startup gets its own budget once this process exits.
                    waiting.Restart();
                    break;

                default:
                    if (waiting.Elapsed >= s_startupTimeout)
                        throw new IOException("Another instance did not finish starting.");
                    break;
            }

            Thread.Sleep(50);
        }

        return Start();

        int? Start()
        {
            RandomAccess.Write(_handle, "S"u8, 0);
            // A version predating this lock may still own the socket.
            return TryForward(_socketPath, action);
        }
    }

    internal void SetAccepting(bool accepting)
    {
        try
        {
            RandomAccess.Write(_handle, accepting ? "R"u8 : "C"u8, 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The kernel lock still prevents overlap. A runtime-directory error
            // must not interrupt resource cleanup or leave the user unable to quit.
            Trace.WriteLine($"[GuiInstance] Could not publish launch state: {ex.Message}");
        }
    }

    private byte ReadState()
    {
        Span<byte> state = stackalloc byte[1];
        return RandomAccess.Read(_handle, state, 0) == 1 ? state[0] : (byte)0;
    }

    public void Dispose() => _handle.Dispose();

    internal static int? TryForward(string socketPath, CliAction action)
    {
        if (action.Kind == CliActionKind.BareToggle)
        {
            if (ControlSocketClient.TrySendToggle(socketPath, out var error))
                return 0;
            return error is null ? null : throw new IOException(error);
        }

        if (action.Page is { } page)
            return SettingsPageCommand.TryHandOff(socketPath, page, out var exitCode) ? exitCode : null;

        if (!ControlSocketClient.IsLivePeer(socketPath))
        {
            return File.Exists(socketPath)
                ? throw new IOException("Could not verify the control socket.")
                : null;
        }

        Console.Error.WriteLine("TypeWhisper is already running.");
        return 0;
    }
}
