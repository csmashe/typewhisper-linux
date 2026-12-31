using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using TypeWhisper.Core;

namespace TypeWhisper.Linux.Services.Ipc;

/// <summary>
///     Resolves the path to the TypeWhisper IPC control socket and ensures the
///     containing directory exists with user-only permissions.
/// </summary>
/// <remarks>
///     Preferred: <c>$XDG_RUNTIME_DIR/typewhisper/control.sock</c> (runtime dir is
///     already 0700 via systemd-logind). Falls back to
///     <c>TypeWhisperEnvironment.BasePath/Runtime/control.sock</c> with an explicit
///     chmod 0700 when <c>XDG_RUNTIME_DIR</c> is absent or unusable.
/// </remarks>
internal static partial class SocketPathResolver
{
    private const string ControlSocketFileName = "control.sock";
    private const string ApiSocketFileName = "api.sock";
    private const string RuntimeSubdirectory = "typewhisper";

    // sockaddr_un.sun_path holds 108 bytes, including the terminating NUL.
    private const int MaxSocketPathBytes = 107;

    /// <summary>
    ///     The profile that still has to move to the data folder, if any. An older instance that runs
    ///     without <c>XDG_RUNTIME_DIR</c> has its sockets there, and creating the fallback directory in
    ///     the data folder would prevent the move.
    /// </summary>
    internal static string? UnmovedProfileFolder { get; set; }

    internal static string DefaultFallbackDirectory =>
        Path.Join(TypeWhisperEnvironment.BasePath, "Runtime");

    // statx(2) ABI: kernel-defined struct, arch-independent. stx_uid is at
    // offset 20 (after stx_mask:4, stx_blksize:4, stx_attributes:8, stx_nlink:4).
    // We allocate the full 256-byte buffer the kernel writes into and read
    // only the owner uid.
    private const int StatxBufSize = 256;
    private const int StatxUidOffset = 20;
    private const int AtFdcwd = -100;
    private const int AtSymlinkNofollow = 0x100;
    private const uint StatxUid = 0x00000008;

    /// <summary>
    ///     Resolves the control-socket path, creating any missing parent
    ///     directories with appropriate permissions. Does not create the socket
    ///     file itself — that's the server's job.
    /// </summary>
    public static string ResolveControlSocketPath()
    {
        return ResolveControlSocketPath(DefaultFallbackDirectory);
    }

    internal static string ResolveControlSocketPath(string fallbackDirectory)
    {
        return ResolveSocketPath(fallbackDirectory, ControlSocketFileName);
    }

    /// <summary>
    ///     Resolves the API-socket path in the same private runtime directory
    ///     as the control socket without creating the socket file.
    /// </summary>
    public static string ResolveApiSocketPath()
    {
        return ResolveApiSocketPath(DefaultFallbackDirectory);
    }

    internal static string ResolveApiSocketPath(string fallbackDirectory)
    {
        return ResolveSocketPath(fallbackDirectory, ApiSocketFileName);
    }

    /// <summary>
    ///     Resolves the private directory that holds the app's sockets, creating it owner-only;
    ///     transcription workers connect back through sockets placed here.
    /// </summary>
    public static string ResolveSocketDirectory()
    {
        return ResolveSocketDirectory(DefaultFallbackDirectory);
    }

    /// <summary>
    ///     Explains which folder makes <paramref name="socketPath" /> too long for a Unix socket,
    ///     or returns null when the path fits.
    /// </summary>
    internal static string? DescribeTooLongPath(string socketPath)
    {
        var excess = Encoding.UTF8.GetByteCount(socketPath) - MaxSocketPathBytes;
        if (excess <= 0)
        {
            return null;
        }

        // The path may be another instance's, so its layout tells the source, not our environment.
        var socketDirectory = Path.GetDirectoryName(socketPath);
        var folder = Path.GetDirectoryName(socketDirectory) ?? "";
        var source = Path.GetFileName(socketDirectory) == RuntimeSubdirectory
            ? "XDG_RUNTIME_DIR"
            : "the data folder, used because XDG_RUNTIME_DIR is not set or not usable";
        return $"the folder path is too long for the control socket: {folder} ({source}). "
               + $"It can have at most {Encoding.UTF8.GetByteCount(folder) - excess} bytes.";
    }

    private static string ResolveSocketPath(string fallbackDirectory, string socketFileName)
    {
        return Path.Join(ResolveSocketDirectory(fallbackDirectory), socketFileName);
    }

    private static string ResolveSocketDirectory(string fallbackDirectory)
    {
        var uid = (int)geteuid();
        var xdg = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrEmpty(xdg) && Directory.Exists(xdg))
        {
            var dir = Path.Join(xdg, RuntimeSubdirectory);
            try
            {
                PreparePrivateDirectory(dir, uid);
                return dir;
            }
            catch (Exception ex)
            {
                Trace.WriteLine(
                    $"[SocketPathResolver] XDG path {dir} unusable: {ex.Message}. Falling back to {fallbackDirectory}."
                );
            }
        }

        if (UnmovedProfileFolder is { } unmovedProfile)
        {
            return Path.Join(unmovedProfile, "Runtime");
        }

        PreparePrivateDirectory(fallbackDirectory, uid);
        Trace.WriteLine(
            $"[SocketPathResolver] Using user-data socket directory {fallbackDirectory}."
        );
        return fallbackDirectory;
    }

    /// <summary>Best-effort <c>chmod</c>; logs on failure but never throws.</summary>
    public static void TryChmod(string path, uint mode)
    {
        try
        {
            var rc = chmod(path, mode);
            if (rc != 0)
            {
                Trace.WriteLine(
                    $"[SocketPathResolver] chmod({path}, 0{Convert.ToString(mode, 8)}) returned {rc}."
                );
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[SocketPathResolver] chmod({path}) threw: {ex.Message}");
        }
    }

    private static void PreparePrivateDirectory(string directory, int uid)
    {
        try
        {
            // Create owner-only in the mkdir itself so a newly created directory is never
            // briefly world-traversable between creation and the chmod below.
#pragma warning disable CA1416 // TypeWhisper.Linux is a Linux-only assembly.
            Directory.CreateDirectory(
                directory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            );
#pragma warning restore CA1416
        }
        catch (Exception ex)
        {
            throw new IOException(
                $"Could not create private control socket directory {directory}.",
                ex
            );
        }

        // Still required for a directory that already existed — CreateDirectory only applies
        // the mode to directories it creates.
        TryChmod(directory, 0b111_000_000); // 0700
        if (!IsDirectoryPrivateAndOwned(directory, uid))
        {
            throw new IOException(
                $"Could not secure private control socket directory {directory} with owner-only mode 0700."
            );
        }
    }

    private static bool IsDirectoryPrivateAndOwned(string path, int uid)
    {
        try
        {
            if (!TryGetOwnerUid(path, out var ownerUid))
            {
                Trace.WriteLine($"[SocketPathResolver] Could not determine owner of {path}.");
                return false;
            }

            if (ownerUid == uid)
            {
                return DirectoryHasExpectedMode(
                    path,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                );
            }

            Trace.WriteLine(
                $"[SocketPathResolver] {path} not owned by uid {uid} (actual {ownerUid})."
            );
            return false;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[SocketPathResolver] Could not validate {path}: {ex.Message}");
            return false;
        }
    }

    /// <summary>Whether <paramref name="path" /> itself, not a link's target, belongs to this user.</summary>
    internal static bool IsOwnedByCurrentUser(string path)
    {
        return TryGetOwnerUid(path, out var ownerUid) && ownerUid == (int)geteuid();
    }

    private static bool TryGetOwnerUid(string path, out int ownerUid)
    {
        ownerUid = -1;
        var buffer = Marshal.AllocHGlobal(StatxBufSize);
        try
        {
            for (var i = 0; i < StatxBufSize; i++)
            {
                Marshal.WriteByte(buffer, i, 0);
            }

            var rc = statx(AtFdcwd, path, AtSymlinkNofollow, StatxUid, buffer);
            if (rc != 0)
            {
                Trace.WriteLine($"[SocketPathResolver] statx({path}) returned {rc}.");
                return false;
            }

            ownerUid = Marshal.ReadInt32(buffer, StatxUidOffset);
            return true;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[SocketPathResolver] statx({path}) threw: {ex.Message}");
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static bool DirectoryHasExpectedMode(string path, UnixFileMode expected)
    {
        try
        {
#pragma warning disable CA1416 // TypeWhisper.Linux is a Linux-only assembly.
            var mode = File.GetUnixFileMode(path);
#pragma warning restore CA1416
            // We require user-only bits with no group/other access.
            const UnixFileMode forbidden =
                UnixFileMode.GroupRead
                | UnixFileMode.GroupWrite
                | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead
                | UnixFileMode.OtherWrite
                | UnixFileMode.OtherExecute;
            return (mode & forbidden) == 0 && (mode & expected) == expected;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[SocketPathResolver] Could not stat {path}: {ex.Message}");
            return false;
        }
    }

    // ReSharper disable once InconsistentNaming -- native libc function name; LibraryImport EntryPoint defaults to the method name.
    [LibraryImport("libc", SetLastError = true)]
    private static partial uint geteuid();

    // ReSharper disable once InconsistentNaming -- native libc function name; LibraryImport EntryPoint defaults to the method name.
    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int chmod(string path, uint mode);

    // ReSharper disable once InconsistentNaming -- native libc function name; LibraryImport EntryPoint defaults to the method name.
    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int statx(
        int dirfd,
        string pathname,
        int flags,
        uint mask,
        IntPtr statxbuf
    );
}
