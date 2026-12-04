using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace TypeWhisper.Linux.Services.Insertion;

/// <summary>
///     Puts a multi-format clipboard back on Wayland. wl-copy serves a single MIME type, so it
///     cannot rebuild an HTML or image clipboard. This speaks the same data-control protocol
///     (ext_data_control_v1, or wlr_data_control_unstable_v1 on older compositors) and offers
///     every captured type from one source. This process serves the data until another client
///     takes the selection. Compositors without data-control (GNOME) report false.
/// </summary>
internal static partial class WaylandDataControlClipboard
{
    private static readonly TimeSpan s_roundTripTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan s_writeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    ///     Connects and prepares the source first, then asks <paramref name="stillOwnsClipboard" />
    ///     right before taking the selection, so a copy made during setup is not overwritten.
    ///     A newer copy counts as handled (true): there is nothing to restore over it.
    /// </summary>
    public static async Task<bool> TrySetAsync(
        IReadOnlyList<ClipboardFormatData> formats,
        Func<Task<bool>> stillOwnsClipboard
    )
    {
        // The msghdr/cmsghdr layouts below are the 64-bit Linux ones.
        if (formats.Count == 0 || IntPtr.Size != 8 || ResolveSocketPath() is not { } path)
        {
            return false;
        }

        Connection? connection = null;
        try
        {
            connection = await Task.Run(() => new Connection(path, formats)).ConfigureAwait(false);
            if (!await Task.Run(connection.TryPrepare).ConfigureAwait(false))
            {
                connection.Dispose();
                return false;
            }

            if (!await stillOwnsClipboard().ConfigureAwait(false))
            {
                connection.Dispose();
                return true;
            }

            // Claimed on this continuation, not queued, so nothing runs between check and claim.
            if (!connection.TryClaimSelection())
            {
                connection.Dispose();
                return false;
            }

            var owned = connection;
            new Thread(() => owned.ServeUntilReplaced()) { IsBackground = true, Name = "Wayland clipboard source" }
                .Start();
            return true;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[TextInsertionService] Wayland rich clipboard restore failed: {ex.Message}");
            connection?.Dispose();
            return false;
        }
    }

    private static string? ResolveSocketPath()
    {
        var display = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY");
        if (string.IsNullOrEmpty(display))
        {
            return null;
        }

        if (Path.IsPathRooted(display))
        {
            return display;
        }

        var runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        return string.IsNullOrEmpty(runtimeDir) ? null : Path.Combine(runtimeDir, display);
    }

    private sealed class Connection : IDisposable
    {
        private const uint DisplayId = 1;
        private const ushort DisplayError = 0;
        private const ushort RegistryGlobal = 0;
        private const ushort SourceSend = 0;
        private const ushort SourceCancelled = 1;
        private const ushort DeviceFinished = 2;

        private readonly Dictionary<string, byte[]> _data = new(StringComparer.Ordinal);
        private readonly IReadOnlyList<ClipboardFormatData> _formats;
        private readonly Queue<int> _receivedFds = new();
        private readonly Socket _socket;
        private byte[] _buffer = new byte[4096];
        private int _bufferEnd;
        private int _bufferStart;
        private uint _deviceId;
        private bool _disposed;
        private uint _nextId = 2;
        private uint _sourceId;
        private bool _stillOwned = true;

        public Connection(string path, IReadOnlyList<ClipboardFormatData> formats)
        {
            _formats = formats;
            foreach (var format in formats)
            {
                _data.TryAdd(format.MimeType, format.Data);
            }

            _socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                _socket.Connect(new UnixDomainSocketEndPoint(path));
            }
            catch
            {
                _socket.Dispose();
                throw;
            }
        }

        private int SocketFd => (int)_socket.SafeHandle.DangerousGetHandle();

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _socket.Dispose();
            while (_receivedFds.TryDequeue(out var fd))
            {
                _ = Close(fd);
            }
        }

        public bool TryPrepare()
        {
            var registryId = _nextId++;
            Send(DisplayId, 1, registryId); // wl_display.get_registry

            uint? managerName = null, seatName = null;
            var managerInterface = "";
            if (!RoundTrip(OnEvent))
            {
                return false;
            }

            if (managerName is null || seatName is null)
            {
                Trace.WriteLine(
                    "[TextInsertionService] Wayland rich clipboard restore unavailable: the compositor offers no data-control protocol."
                );
                return false;
            }

            var managerId = _nextId++;
            var seatId = _nextId++;
            _sourceId = _nextId++;
            _deviceId = _nextId++;
            Send(registryId, 0, managerName.Value, managerInterface, 1u, managerId); // wl_registry.bind
            Send(registryId, 0, seatName.Value, "wl_seat", 1u, seatId);
            Send(managerId, 0, _sourceId); // create_data_source
            foreach (var format in _formats)
            {
                Send(_sourceId, 0, format.MimeType); // source.offer
            }

            Send(managerId, 1, _deviceId, seatId); // get_data_device
            return RoundTrip(HandleSetupEvent);

            void OnEvent(uint objectId, ushort opcode, byte[] payload)
            {
                if (objectId != registryId || opcode != RegistryGlobal)
                {
                    return;
                }

                var offset = 0;
                var name = ReadUInt(payload, ref offset);
                var iface = ReadString(payload, ref offset);
                switch (iface)
                {
                    case "ext_data_control_manager_v1":
                        managerName = name;
                        managerInterface = iface;
                        break;
                    case "zwlr_data_control_manager_v1" when managerInterface != "ext_data_control_manager_v1":
                        managerName = name;
                        managerInterface = iface;
                        break;
                    case "wl_seat" when seatName is null:
                        seatName = name;
                        break;
                }
            }
        }

        public bool TryClaimSelection()
        {
            Send(_deviceId, 0, _sourceId); // device.set_selection

            // The compositor answers protocol errors before the sync, and a client such as a
            // clipboard manager may already request the data here.
            _stillOwned = true;
            return RoundTrip(HandleSetupEvent) && _stillOwned;
        }

        private void HandleSetupEvent(uint objectId, ushort opcode, byte[] payload)
        {
            if (!HandleSourceEvent(objectId, opcode, payload))
            {
                _stillOwned = false;
            }
        }

        public void ServeUntilReplaced()
        {
            try
            {
                while (TryReadEvent(-1, out var objectId, out var opcode, out var payload))
                {
                    if (!HandleSourceEvent(objectId, opcode, payload))
                    {
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[TextInsertionService] Wayland rich clipboard source stopped: {ex.Message}");
            }
            finally
            {
                Dispose();
            }
        }

        // False once the source no longer owns the selection.
        private bool HandleSourceEvent(uint objectId, ushort opcode, byte[] payload)
        {
            if (objectId == DisplayId && opcode == DisplayError)
            {
                throw new InvalidOperationException("the compositor reported a protocol error");
            }

            if (objectId == _sourceId && opcode == SourceSend)
            {
                var offset = 0;
                var mimeType = ReadString(payload, ref offset);
                if (!_receivedFds.TryDequeue(out var fd))
                {
                    return true;
                }

                if (_data.TryGetValue(mimeType, out var bytes))
                {
                    // A slow reader must not stall the event loop.
                    _ = Task.Run(() => WriteAndClose(fd, bytes));
                }
                else
                {
                    _ = Close(fd);
                }

                return true;
            }

            return !(objectId == _sourceId && opcode == SourceCancelled)
                   && !(objectId == _deviceId && opcode == DeviceFinished);
        }

        private bool RoundTrip(Action<uint, ushort, byte[]> onEvent)
        {
            var callbackId = _nextId++;
            Send(DisplayId, 0, callbackId); // wl_display.sync
            var deadline = Stopwatch.StartNew();
            while (true)
            {
                var remaining = s_roundTripTimeout - deadline.Elapsed;
                if (remaining <= TimeSpan.Zero
                    || !TryReadEvent((int)remaining.TotalMilliseconds, out var objectId, out var opcode, out var payload))
                {
                    return false;
                }

                if (objectId == callbackId)
                {
                    return true;
                }

                if (objectId == DisplayId && opcode == DisplayError)
                {
                    var offset = 4;
                    var code = ReadUInt(payload, ref offset);
                    Trace.WriteLine(
                        $"[TextInsertionService] Wayland rich clipboard restore failed: protocol error {code}: {ReadString(payload, ref offset)}"
                    );
                    return false;
                }

                onEvent(objectId, opcode, payload);
            }
        }

        private void Send(uint objectId, ushort opcode, params object[] args)
        {
            var body = new List<byte>();
            foreach (var arg in args)
            {
                switch (arg)
                {
                    case uint value:
                        body.AddRange(BitConverter.GetBytes(value));
                        break;
                    case string value:
                        var bytes = Encoding.UTF8.GetBytes(value);
                        body.AddRange(BitConverter.GetBytes((uint)bytes.Length + 1));
                        body.AddRange(bytes);
                        body.Add(0);
                        while (body.Count % 4 != 0)
                        {
                            body.Add(0);
                        }

                        break;
                    default:
                        throw new ArgumentException($"Unsupported Wayland argument {arg.GetType()}");
                }
            }

            var message = new byte[8 + body.Count];
            BitConverter.GetBytes(objectId).CopyTo(message, 0);
            BitConverter.GetBytes(((uint)message.Length << 16) | opcode).CopyTo(message, 4);
            body.CopyTo(message, 8);
            var sent = 0;
            while (sent < message.Length)
            {
                sent += _socket.Send(message, sent, message.Length - sent, SocketFlags.None);
            }
        }

        private bool TryReadEvent(int timeoutMs, out uint objectId, out ushort opcode, out byte[] payload)
        {
            objectId = 0;
            opcode = 0;
            payload = [];
            while (true)
            {
                var available = _bufferEnd - _bufferStart;
                if (available >= 8)
                {
                    var header = BitConverter.ToUInt32(_buffer, _bufferStart + 4);
                    var size = (int)(header >> 16);
                    if (size < 8)
                    {
                        throw new InvalidOperationException("malformed Wayland message");
                    }

                    if (available >= size)
                    {
                        objectId = BitConverter.ToUInt32(_buffer, _bufferStart);
                        opcode = (ushort)(header & 0xFFFF);
                        payload = _buffer.AsSpan(_bufferStart + 8, size - 8).ToArray();
                        _bufferStart += size;
                        return true;
                    }
                }

                if (!Receive(timeoutMs))
                {
                    return false;
                }
            }
        }

        // Appends the next chunk from the socket, collecting any passed fds. False on EOF or timeout.
        private unsafe bool Receive(int timeoutMs)
        {
            if (_bufferStart > 0)
            {
                Buffer.BlockCopy(_buffer, _bufferStart, _buffer, 0, _bufferEnd - _bufferStart);
                _bufferEnd -= _bufferStart;
                _bufferStart = 0;
            }

            if (_bufferEnd == _buffer.Length)
            {
                Array.Resize(ref _buffer, _buffer.Length * 2);
            }

            var pollFd = new PollFd { Fd = SocketFd, Events = PollIn };
            int ready;
            do
            {
                ready = Poll(&pollFd, 1, timeoutMs);
            } while (ready < 0 && Marshal.GetLastPInvokeError() == Eintr);

            if (ready <= 0)
            {
                return false;
            }

            const int controlLength = 256;
            var control = stackalloc byte[controlLength];
            nint received;
            fixed (byte* data = &_buffer[_bufferEnd])
            {
                var iov = new IoVec { Base = (IntPtr)data, Length = (nuint)(_buffer.Length - _bufferEnd) };
                var header = new MsgHdr
                {
                    Iov = (IntPtr)(&iov),
                    IovLen = 1,
                    Control = (IntPtr)control,
                    ControlLen = controlLength,
                };
                do
                {
                    received = RecvMsg(SocketFd, &header, MsgDontWait | MsgCmsgCloexec);
                } while (received < 0 && Marshal.GetLastPInvokeError() == Eintr);

                if (received > 0)
                {
                    CollectFds(control, (int)header.ControlLen);
                }

                // Lost descriptors would pair later send events with the wrong fds.
                if ((header.Flags & MsgCtrunc) != 0)
                {
                    throw new InvalidOperationException("Wayland ancillary data was truncated");
                }
            }

            if (received <= 0)
            {
                return false;
            }

            _bufferEnd += (int)received;
            return true;
        }

        private unsafe void CollectFds(byte* control, int length)
        {
            const int headerSize = 16; // cmsg_len (size_t), cmsg_level, cmsg_type
            var offset = 0;
            while (offset + headerSize <= length)
            {
                var cmsgLength = (int)*(nuint*)(control + offset);
                var level = *(int*)(control + offset + 8);
                var type = *(int*)(control + offset + 12);
                if (cmsgLength < headerSize)
                {
                    return;
                }

                if (level == SolSocket && type == ScmRights)
                {
                    for (var fdOffset = headerSize; fdOffset + 4 <= cmsgLength; fdOffset += 4)
                    {
                        _receivedFds.Enqueue(*(int*)(control + offset + fdOffset));
                    }
                }

                offset += (cmsgLength + 7) & ~7;
            }
        }

        private static unsafe void WriteAndClose(int fd, byte[] data)
        {
            try
            {
                // Non-blocking writes bounded by a deadline, so a reader that stops draining
                // cannot hold this thread, the fd and the payload forever.
                var flags = Fcntl(fd, FGetFl, 0);
                if (flags < 0 || (flags & ONonBlock) == 0 && Fcntl(fd, FSetFl, flags | ONonBlock) < 0)
                {
                    return;
                }

                var deadline = Stopwatch.StartNew();
                fixed (byte* start = data)
                {
                    var written = 0;
                    while (written < data.Length)
                    {
                        var remaining = s_writeTimeout - deadline.Elapsed;
                        if (remaining <= TimeSpan.Zero)
                        {
                            return; // the reader stalled
                        }

                        var result = Write(fd, start + written, (nuint)(data.Length - written));
                        if (result > 0)
                        {
                            written += (int)result;
                            continue;
                        }

                        var error = Marshal.GetLastPInvokeError();
                        if (result < 0 && error == Eintr)
                        {
                            continue;
                        }

                        if (result == 0 || error != Eagain)
                        {
                            return; // the reader went away
                        }

                        var pollFd = new PollFd { Fd = fd, Events = PollOut };
                        _ = Poll(&pollFd, 1, (int)Math.Ceiling(remaining.TotalMilliseconds));
                    }
                }
            }
            finally
            {
                _ = Close(fd);
            }
        }

        private static uint ReadUInt(byte[] payload, ref int offset)
        {
            var value = BitConverter.ToUInt32(payload, offset);
            offset += 4;
            return value;
        }

        private static string ReadString(byte[] payload, ref int offset)
        {
            var length = (int)ReadUInt(payload, ref offset);
            var value = length == 0 ? "" : Encoding.UTF8.GetString(payload, offset, length - 1);
            offset += (length + 3) & ~3;
            return value;
        }
    }

    private const int Eintr = 4;
    private const int Eagain = 11;
    private const short PollIn = 1;
    private const short PollOut = 4;
    private const int MsgCtrunc = 0x8;
    private const int MsgDontWait = 0x40;
    private const int MsgCmsgCloexec = 0x40000000;
    private const int SolSocket = 1;
    private const int ScmRights = 1;
    private const int FGetFl = 3;
    private const int FSetFl = 4;
    private const int ONonBlock = 0x800;

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoVec
    {
        public IntPtr Base;
        public nuint Length;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MsgHdr
    {
        public IntPtr Name;
        public uint NameLen;
        public IntPtr Iov;
        public nuint IovLen;
        public IntPtr Control;
        public nuint ControlLen;
        public int Flags;
    }

    [LibraryImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static unsafe partial int Poll(PollFd* fds, nuint count, int timeout);

    [LibraryImport("libc", EntryPoint = "recvmsg", SetLastError = true)]
    private static unsafe partial nint RecvMsg(int socket, MsgHdr* message, int flags);

    [LibraryImport("libc", EntryPoint = "write", SetLastError = true)]
    private static unsafe partial nint Write(int fd, byte* buffer, nuint count);

    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static partial int Fcntl(int fd, int command, int argument);

    [LibraryImport("libc", EntryPoint = "close")]
    private static partial int Close(int fd);
}
