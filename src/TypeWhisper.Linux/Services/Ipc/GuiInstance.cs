using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.Text;
using TypeWhisper.Linux.Cli;
using TypeWhisper.Linux.Cli.Commands;

namespace TypeWhisper.Linux.Services.Ipc;

/// <summary>
/// The GUI owns this lock independently of the control socket, from before startup
/// mutations through process exit. Its first byte indicates when to attempt a handoff, and the
/// control socket path of a ready owner follows it.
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
                    var ownerSocketPath = ReadOwnerSocketPath();
                    try
                    {
                        exitCode = TryForward(ownerSocketPath, action);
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
                    if (ReadState() != Ready)
                        continue;
                    if (SocketPathResolver.DescribeTooLongPath(ownerSocketPath) is not { } reason)
                        throw new IOException("The running instance has no control socket.");

                    Console.Error.WriteLine($"TypeWhisper is already running but can't be reached: {reason}");
                    return 1;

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

    /// <param name="accepting">Whether other launches may hand off to this instance.</param>
    /// <param name="socketPath">Where this instance listens, if a profile move changed it.</param>
    internal void SetAccepting(bool accepting, string? socketPath = null)
    {
        try
        {
            RandomAccess.Write(
                _handle,
                accepting ? Encoding.UTF8.GetBytes($"R{socketPath ?? _socketPath}\0") : "C"u8,
                0
            );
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

    // The owner may run with another XDG_RUNTIME_DIR, or have moved the profile that held its socket.
    private string ReadOwnerSocketPath()
    {
        // PATH_MAX. Paths too long for a socket are published too, so a launch can name their folder.
        Span<byte> path = stackalloc byte[4096];
        path = path[..RandomAccess.Read(_handle, path, 1)];
        var end = path.IndexOf((byte)0);
        return end > 0 ? Encoding.UTF8.GetString(path[..end]) : _socketPath;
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
