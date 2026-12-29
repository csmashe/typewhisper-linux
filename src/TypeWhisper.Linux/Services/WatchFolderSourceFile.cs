using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TypeWhisper.Linux.Services;

internal enum WatchFolderWriterState
{
    /// <summary>No program has the file open for writing.</summary>
    None,

    Writing,

    /// <summary>The file or its drive doesn't let us tell.</summary>
    Unknown,
}

/// <summary>
///     What the saved list of processed files identifies a file by. Another file can have the same
///     values, so this alone doesn't allow deleting one.
/// </summary>
internal readonly record struct WatchFolderFileVersion(long Length, long LastWriteTicks)
{
    public static WatchFolderFileVersion? TryRead(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists
                ? new WatchFolderFileVersion(info.Length, info.LastWriteTimeUtc.Ticks)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>
///     Identifies the exact file and content. The change time also moves when a file is renamed or
///     its modification time is set back.
/// </summary>
internal readonly record struct WatchFolderFileStatus(
    ulong Device,
    ulong Inode,
    ulong Length,
    long ModifiedSeconds,
    uint ModifiedNanoseconds,
    long ChangedSeconds,
    uint ChangedNanoseconds
)
{
    public bool IsSameFileAs(WatchFolderFileStatus other)
    {
        return (Device, Inode) == (other.Device, other.Inode);
    }
}

/// <param name="State">Whether the file is open for writing.</param>
/// <param name="Status">Set only when it isn't, and needed to delete the file.</param>
internal readonly record struct WatchFolderWriterCheck(
    WatchFolderWriterState State,
    WatchFolderFileStatus? Status
);

internal static partial class WatchFolderSourceFile
{
    // Linux values, the same on x86-64 and arm64.
    private const int OpenFlags = 0x800 | 0x80000; // O_RDONLY | O_NONBLOCK | O_CLOEXEC
    private const int SetSignal = 10; // F_SETSIG
    private const int SetLease = 1024; // F_SETLEASE
    private const int GetLease = 1025; // F_GETLEASE
    private const int ReadLock = 0; // F_RDLCK
    private const int Unlock = 2; // F_UNLCK
    private const int SignalUrgent = 23; // SIGURG
    private const int WouldBlock = 11; // EAGAIN
    private const int CurrentDirectory = -100; // AT_FDCWD
    private const int EmptyPath = 0x1000; // AT_EMPTY_PATH
    private const uint BasicStatus = 0x7FF; // STATX_BASIC_STATS
    private const uint NoReplace = 1; // RENAME_NOREPLACE
    private const int AlreadyExists = 17; // EEXIST

    /// <summary>
    ///     Sees writers of any user or sandbox without elevated rights, but only for files this user
    ///     owns.
    /// </summary>
    public static WatchFolderWriterCheck CheckWriters(string path)
    {
        using var file = open(path, OpenFlags);
        var state = TakeLease(file);
        if (state is not WatchFolderWriterState.None)
        {
            return new WatchFolderWriterCheck(state, null);
        }

        try
        {
            return statx(file, "", EmptyPath, BasicStatus, out var status) == 0
                ? new WatchFolderWriterCheck(state, status.ToFileStatus())
                : new WatchFolderWriterCheck(WatchFolderWriterState.Unknown, null);
        }
        finally
        {
            ReleaseLease(file);
        }
    }

    /// <summary>
    ///     Deletes the file only if it is still the one <paramref name="expected" /> describes and
    ///     nothing is writing to it. Holds a lease throughout, so a program that opens the file for
    ///     writing waits until we are done. Only one that does so between the last check and the
    ///     deletion on the next line is missed.
    /// </summary>
    /// <param name="path">The file to delete.</param>
    /// <param name="expected">The status from <see cref="CheckWriters" />.</param>
    /// <param name="observer">Test hook, called before and after the file gets its private name.</param>
    /// <returns><see langword="false" /> when the file was kept because it changed.</returns>
    public static bool TryDelete(
        string path,
        WatchFolderFileStatus expected,
        Action<string>? observer = null
    )
    {
        using var file = open(path, OpenFlags);
        if (TakeLease(file) is not WatchFolderWriterState.None)
        {
            return false;
        }

        try
        {
            if (
                statx(file, "", EmptyPath, BasicStatus, out var status) != 0
                || status.ToFileStatus() != expected
            )
            {
                return false;
            }

            observer?.Invoke(path);

            // Another file may take over the name at any moment, so delete under a private one.
            // It keeps the extension: if we crash here, the next scan picks the file up again.
            var privatePath = Path.Join(
                Path.GetDirectoryName(path),
                $"typewhisper-deleting-{Guid.NewGuid():N}{Path.GetExtension(path)}"
            );
            if (!TryRename(path, privatePath))
            {
                return false;
            }

            try
            {
                observer?.Invoke(privatePath);
                using var renamed = open(privatePath, OpenFlags);
                var unchanged =
                    statx(renamed, "", EmptyPath, BasicStatus, out var renamedStatus) == 0
                    && renamedStatus.ToFileStatus().IsSameFileAs(expected)
                    // The kernel reports another type once a writer is waiting for the lease.
                    && fcntl(file, GetLease, 0) == ReadLock;
                if (unchanged)
                {
                    File.Delete(privatePath);
                }

                return unchanged;
            }
            finally
            {
                if (Path.Exists(privatePath))
                {
                    Restore(privatePath, path);
                }
            }
        }
        finally
        {
            ReleaseLease(file);
        }
    }

    // The kernel refuses a read lease while the file is open for writing anywhere.
    private static WatchFolderWriterState TakeLease(SafeFileHandle file)
    {
        if (file.IsInvalid)
        {
            // A program holding a write lease of its own makes a non-blocking open fail this way.
            return Marshal.GetLastPInvokeError() == WouldBlock
                ? WatchFolderWriterState.Writing
                : WatchFolderWriterState.Unknown;
        }

        // Elsewhere, such as on a network drive, a writer on another computer is invisible.
        if (fstatfs(file, out var fileSystem) != 0 || !IsLocalFileSystem(fileSystem.Type))
        {
            return WatchFolderWriterState.Unknown;
        }

        // A program that opens the file during the lease signals us. The default signal, SIGIO,
        // would end the process; SIGURG is ignored.
        if (fcntl(file, SetSignal, SignalUrgent) != 0)
        {
            return WatchFolderWriterState.Unknown;
        }

        if (fcntl(file, SetLease, ReadLock) == 0)
        {
            return WatchFolderWriterState.None;
        }

        return Marshal.GetLastPInvokeError() == WouldBlock
            ? WatchFolderWriterState.Writing
            : WatchFolderWriterState.Unknown;
    }

    private static void ReleaseLease(SafeFileHandle file)
    {
        _ = fcntl(file, SetLease, Unlock);
    }

    private static void Restore(string privatePath, string path)
    {
        var baseName = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        var restoredPath = path;
        for (var suffix = 1; !TryRename(privatePath, restoredPath); suffix++)
        {
            restoredPath = Path.Join(
                Path.GetDirectoryName(path),
                $"{baseName} ({suffix}){extension}"
            );
        }
    }

    // File.Move can replace an existing file, and can fall back to copying.
    private static bool TryRename(string path, string newPath)
    {
        if (renameat2(CurrentDirectory, path, CurrentDirectory, newPath, NoReplace) == 0)
        {
            return true;
        }

        return Marshal.GetLastPInvokeError() == AlreadyExists
            ? false
            : throw new IOException(
                $"Could not rename '{path}' to '{newPath}': {Marshal.GetLastPInvokeErrorMessage()}"
            );
    }

    private static bool IsLocalFileSystem(long type)
    {
        return (uint)type
            is 0xEF53 // ext2, ext3, ext4
            or 0x9123683E // btrfs
            or 0x58465342 // xfs
            or 0xF2F52010 // f2fs
            or 0x2FC12FC1 // zfs
            or 0xCA451A4E // bcachefs
            or 0x01021994 // tmpfs
            or 0x4D44 // vfat
            or 0x2011BAB0 // exfat
            or 0x7366746E; // ntfs3
    }

    // Only the first field is read; the buffer is larger than the kernel's 120-byte struct.
    [StructLayout(LayoutKind.Sequential, Size = 256)]
    private struct FileSystemStatus
    {
        public long Type;
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct StatxBuffer
    {
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(40)] public ulong Length;
        [FieldOffset(96)] public long ChangedSeconds;
        [FieldOffset(104)] public uint ChangedNanoseconds;
        [FieldOffset(112)] public long ModifiedSeconds;
        [FieldOffset(120)] public uint ModifiedNanoseconds;
        [FieldOffset(136)] public ulong Device; // major and minor number

        public readonly WatchFolderFileStatus ToFileStatus()
        {
            return new WatchFolderFileStatus(
                Device,
                Inode,
                Length,
                ModifiedSeconds,
                ModifiedNanoseconds,
                ChangedSeconds,
                ChangedNanoseconds
            );
        }
    }

    // ReSharper disable InconsistentNaming -- native libc function names; LibraryImport EntryPoint defaults to the method name.
    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial SafeFileHandle open(string path, int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int fstatfs(SafeFileHandle file, out FileSystemStatus status);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int statx(
        SafeFileHandle file,
        string path,
        int flags,
        uint mask,
        out StatxBuffer status
    );

    [LibraryImport("libc", SetLastError = true)]
    private static partial int fcntl(SafeFileHandle file, int command, int argument);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int renameat2(
        int oldDirectory,
        string oldPath,
        int newDirectory,
        string newPath,
        uint flags
    );
    // ReSharper restore InconsistentNaming
}
