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
    private const int MaxPendingWrites = 4;
    private static readonly TimeSpan s_roundTripTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan s_writeTimeout = TimeSpan.FromSeconds(10);

    // 0 = not probed yet, 1 = available, 2 = unavailable.
    private static int s_availability;

    /// <summary>Whether the compositor offers a data-control manager. A definite answer is cached.</summary>
    public static async Task<bool> IsAvailableAsync()
    {
        switch (Volatile.Read(ref s_availability))
        {
            case 1:
                return true;
            case 2:
                return false;
        }

        if (IntPtr.Size != 8 || ResolveSocketPath() is not { } path)
        {
            return false;
        }

        try
        {
            var available = await Task.Run(() =>
            {
                using var connection = new Connection(path, []);
                return connection.TryDiscover();
            }).ConfigureAwait(false);
            if (available is not { } known)
            {
                return false;
            }

            Volatile.Write(ref s_availability, known ? 1 : 2);
            if (!known)
            {
                TraceUnavailable();
            }

            return known;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[TextInsertionService] Wayland data-control probe failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    ///     Connects and prepares the source first, then asks <paramref name="stillOwnsClipboard" />
    ///     (true: still ours, false: a newer copy, null: unknown) right before taking the
    ///     selection, so a copy made during setup is not overwritten.
    /// </summary>
    public static Task<RichClipboardRestoreResult> TrySetAsync(
        IReadOnlyList<ClipboardFormatData> formats,
        Func<Task<bool?>> stillOwnsClipboard
    ) =>
        ResolveSocketPath() is { } path
            ? TrySetAsync(path, formats, stillOwnsClipboard)
            : Task.FromResult(RichClipboardRestoreResult.Failed);

    internal static async Task<RichClipboardRestoreResult> TrySetAsync(
        string path,
        IReadOnlyList<ClipboardFormatData> formats,
        Func<Task<bool?>> stillOwnsClipboard
    )
    {
        // The msghdr/cmsghdr layouts below are the 64-bit Linux ones.
        if (formats.Count == 0 || IntPtr.Size != 8)
        {
            return RichClipboardRestoreResult.Failed;
        }

        Connection? connection = null;
        try
        {
            connection = await Task.Run(() => new Connection(path, formats)).ConfigureAwait(false);
            if (!await Task.Run(connection.TryPrepare).ConfigureAwait(false))
            {
                connection.Dispose();
                return RichClipboardRestoreResult.Failed;
            }

            switch (await stillOwnsClipboard().ConfigureAwait(false))
            {
                case null:
                    connection.Dispose();
                    return RichClipboardRestoreResult.OwnershipUnknown;
                case false:
                    connection.Dispose();
                    return RichClipboardRestoreResult.Superseded;
            }

            // Best effort: claiming on this continuation saves a local scheduling step, but the
            // compositor can still apply another client's copy before it sees set_selection.
            var result = connection.TryClaimSelection();
            if (result != RichClipboardRestoreResult.Restored)
            {
                connection.Dispose();
                return result;
            }

            new Thread(connection.ServeUntilReplaced) { IsBackground = true, Name = "Wayland clipboard source" }
                .Start();
            return RichClipboardRestoreResult.Restored;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[TextInsertionService] Wayland rich clipboard restore failed: {ex.Message}");
            connection?.Dispose();
            return RichClipboardRestoreResult.Failed;
        }
    }

    // The same lookup as libwayland, which wl-paste and wl-copy use: only an unset WAYLAND_DISPLAY
    // means wayland-0, an empty one names no socket, and a relative name needs an absolute
    // XDG_RUNTIME_DIR.
    internal static string? ResolveSocketPath(string? display, string? runtimeDir)
    {
        display ??= "wayland-0";
        if (display.Length == 0)
        {
            return null;
        }

        if (Path.IsPathRooted(display))
        {
            return display;
        }

        return runtimeDir is null || !Path.IsPathRooted(runtimeDir) ? null : Path.Join(runtimeDir, display);
    }

    private static string? ResolveSocketPath() =>
        ResolveSocketPath(
            Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"),
            Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR")
        );

    private static void TraceUnavailable() =>
        Trace.WriteLine(
            "[TextInsertionService] Wayland rich clipboard restore unavailable: the compositor offers no data-control protocol."
        );

    private enum Reply
    {
        Received,
        TimedOut,
        Failed,
    }

    private sealed class Connection : IDisposable
    {
        private const uint DisplayId = 1;
        private const ushort DisplayError = 0;
        private const ushort RegistryGlobal = 0;
        private const ushort SourceSend = 0;
        private const ushort SourceCancelled = 1;
        private const ushort DeviceSelection = 1;
        private const ushort DeviceFinished = 2;
        private const ushort DevicePrimarySelection = 3;
        private const ushort OfferDestroy = 1;

        private readonly Dictionary<string, byte[]> _data = new(StringComparer.Ordinal);
        private readonly IReadOnlyList<ClipboardFormatData> _formats;
        private readonly Queue<int> _receivedFds = new();
        private readonly Socket _socket;
        private byte[] _buffer = new byte[4096];
        private int _bufferEnd;
        private int _bufferStart;
        // Stopwatch timestamp bounding the current setup step's sends and reply; null while serving.
        private long? _deadline;
        private uint _deviceId;
        private volatile bool _disposed;
        private string _managerInterface = "";
        private uint? _managerName;
        private uint _nextId = 2;
        private int _pendingWrites;
        private uint _primaryOffer;
        private uint _registryId;
        private uint? _seatName;
        private uint _selectionOffer;
        private uint _sourceId;
        private bool _stillOwned = true;
        private bool _superseded;
        private bool _timedOut;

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
                // A Unix connect waits for a full accept backlog only up to the send timeout. Later
                // sends pass MSG_DONTWAIT, so it bounds nothing else.
                _socket.SendTimeout = (int)s_roundTripTimeout.TotalMilliseconds;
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

        // Whether the compositor lists a data-control manager and a seat; null if it did not answer.
        public bool? TryDiscover()
        {
            StartStep();
            _registryId = _nextId++;
            Send(DisplayId, 1, _registryId); // wl_display.get_registry
            if (RoundTrip(OnRegistryEvent) != Reply.Received)
            {
                return null;
            }

            return _managerName is not null && _seatName is not null;
        }

        public bool TryPrepare()
        {
            if (TryDiscover() is not { } available)
            {
                return false;
            }

            if (!available)
            {
                TraceUnavailable();
                return false;
            }

            StartStep();
            var managerId = _nextId++;
            var seatId = _nextId++;
            _sourceId = _nextId++;
            _deviceId = _nextId++;
            Send(_registryId, 0, _managerName!.Value, _managerInterface, 1u, managerId); // wl_registry.bind
            Send(_registryId, 0, _seatName!.Value, "wl_seat", 1u, seatId);
            Send(managerId, 0, _sourceId); // create_data_source
            foreach (var format in _formats)
            {
                Send(_sourceId, 0, format.MimeType); // source.offer
            }

            Send(managerId, 1, _deviceId, seatId); // get_data_device
            return RoundTrip(HandleSetupEvent) == Reply.Received && _stillOwned;
        }

        private void OnRegistryEvent(uint objectId, ushort opcode, byte[] payload)
        {
            if (objectId != _registryId || opcode != RegistryGlobal)
            {
                return;
            }

            var offset = 0;
            var name = ReadUInt(payload, ref offset);
            var iface = ReadString(payload, ref offset);
            switch (iface)
            {
                case "ext_data_control_manager_v1":
                case "zwlr_data_control_manager_v1" when _managerInterface != "ext_data_control_manager_v1":
                    _managerName = name;
                    _managerInterface = iface;
                    break;
                case "wl_seat" when _seatName is null:
                    _seatName = name;
                    break;
            }
        }

        // Failed only on a definite failure: an unanswered sync after set_selection went out may
        // still mean the compositor uses this source, so it keeps serving. A send that fails or
        // times out throws.
        public RichClipboardRestoreResult TryClaimSelection()
        {
            StartStep();
            Send(_deviceId, 0, _sourceId); // device.set_selection

            // The compositor answers protocol errors before the sync, and a client such as a
            // clipboard manager may already request the data here.
            _stillOwned = true;
            var reply = RoundTrip(HandleSetupEvent);
            // A newer copy replaced ours after the compositor applied it.
            if (_superseded)
            {
                return RichClipboardRestoreResult.Superseded;
            }

            // ReSharper disable once InvertIf -- early-return special case; the general result follows
            if (reply == Reply.TimedOut && _stillOwned)
            {
                Trace.WriteLine(
                    "[TextInsertionService] Wayland rich clipboard restore unconfirmed: the compositor did not answer in time; still serving."
                );
                return RichClipboardRestoreResult.Restored;
            }

            return reply == Reply.Received && _stillOwned
                ? RichClipboardRestoreResult.Restored
                : RichClipboardRestoreResult.Failed;
        }

        private void HandleSetupEvent(uint objectId, ushort opcode, byte[] payload)
        {
            if (HandleSourceEvent(objectId, opcode, payload))
            {
                return;
            }

            _stillOwned = false;
            _superseded |= objectId == _sourceId && opcode == SourceCancelled;
        }

        private void StartStep() =>
            _deadline = Stopwatch.GetTimestamp() + (long)(s_roundTripTimeout.TotalSeconds * Stopwatch.Frequency);

        public void ServeUntilReplaced()
        {
            _deadline = null;
            try
            {
                while (TryReadEvent(null, out var objectId, out var opcode, out var payload))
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

                if (!_data.TryGetValue(mimeType, out var bytes))
                {
                    _ = Close(fd);
                    return true;
                }

                // Past the cap the reader gets an empty transfer instead of an unbounded queue.
                if (Interlocked.Increment(ref _pendingWrites) > MaxPendingWrites)
                {
                    Interlocked.Decrement(ref _pendingWrites);
                    _ = Close(fd);
                    return true;
                }

                // A slow reader must not stall the event loop.
                var acceptedAt = Stopwatch.GetTimestamp();
                _ = Task.Run(() => WriteAndClose(fd, bytes, acceptedAt));
                return true;
            }

            // ReSharper disable once InvertIf -- inverting would duplicate the ownership result below
            if (objectId == _deviceId)
            {
                switch (opcode)
                {
                    case DeviceSelection:
                        TrackOffer(ref _selectionOffer, payload);
                        break;
                    case DevicePrimarySelection:
                        TrackOffer(ref _primaryOffer, payload);
                        break;
                }
            }

            return !(objectId == _sourceId && opcode == SourceCancelled)
                   && !(objectId == _deviceId && opcode == DeviceFinished);
        }

        // Destroys the offer a slot drops, so compositor-side offers do not pile up while serving.
        private void TrackOffer(ref uint slot, byte[] payload)
        {
            var offset = 0;
            var offer = ReadUInt(payload, ref offset);
            var previous = slot;
            slot = offer;
            if (previous != 0 && previous != offer)
            {
                Send(previous, OfferDestroy);
            }
        }

        private Reply RoundTrip(Action<uint, ushort, byte[]> onEvent)
        {
            var callbackId = _nextId++;
            Send(DisplayId, 0, callbackId); // wl_display.sync
            while (true)
            {
                if (!TryReadEvent(_deadline, out var objectId, out var opcode, out var payload))
                {
                    return _timedOut ? Reply.TimedOut : Reply.Failed;
                }

                if (objectId == callbackId)
                {
                    return Reply.Received;
                }

                if (objectId == DisplayId && opcode == DisplayError)
                {
                    var offset = 4;
                    var code = ReadUInt(payload, ref offset);
                    Trace.WriteLine(
                        $"[TextInsertionService] Wayland rich clipboard restore failed: protocol error {code}: {ReadString(payload, ref offset)}"
                    );
                    return Reply.Failed;
                }

                onEvent(objectId, opcode, payload);
                // A newer copy replaced ours; nothing after it can change the result.
                if (_superseded)
                {
                    return Reply.Received;
                }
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
            SendAll(message);
        }

        // Non-blocking sends bounded by the step's deadline, so a compositor that stops reading
        // cannot hold the insertion. A partial message breaks the stream, so any failure throws.
        private unsafe void SendAll(byte[] message)
        {
            fixed (byte* start = message)
            {
                var sent = 0;
                while (sent < message.Length)
                {
                    if (RemainingMilliseconds(_deadline) == 0)
                    {
                        throw new TimeoutException("the compositor stopped reading");
                    }

                    var result = SendBytes(SocketFd, start + sent, (nuint)(message.Length - sent), MsgDontWait | MsgNoSignal);
                    if (result > 0)
                    {
                        sent += (int)result;
                        continue;
                    }

                    var error = Marshal.GetLastPInvokeError();
                    if (result < 0 && error == Eintr)
                    {
                        continue;
                    }

                    if (result == 0 || error != Eagain)
                    {
                        throw new IOException($"Wayland socket send failed (errno {error})");
                    }

                    var pollFd = new PollFd { Fd = SocketFd, Events = PollOut };
                    _ = Poll(&pollFd, 1, RemainingMilliseconds(_deadline));
                }
            }
        }

        // deadline is a Stopwatch timestamp shared by every read of a round trip; null waits indefinitely.
        private bool TryReadEvent(long? deadline, out uint objectId, out ushort opcode, out byte[] payload)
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

                if (!Receive(deadline))
                {
                    return false;
                }
            }
        }

        // Appends the next chunk from the socket, collecting any passed fds. False on EOF or timeout.
        private unsafe bool Receive(long? deadline)
        {
            _timedOut = false;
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
            // Recomputed before every poll, so EINTR cannot stretch the wait past the deadline.
            while (true)
            {
                var timeoutMs = RemainingMilliseconds(deadline);
                if (timeoutMs == 0)
                {
                    _timedOut = true;
                    return false;
                }

                var ready = Poll(&pollFd, 1, timeoutMs);
                if (ready > 0)
                {
                    break;
                }

                if (ready < 0 && Marshal.GetLastPInvokeError() != Eintr)
                {
                    return false;
                }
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

        private static int RemainingMilliseconds(long? deadline)
        {
            if (deadline is not { } end)
            {
                return -1;
            }

            var remaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), end);
            return remaining <= TimeSpan.Zero ? 0 : (int)Math.Ceiling(remaining.TotalMilliseconds);
        }

        private unsafe void WriteAndClose(int fd, byte[] data, long acceptedAt)
        {
            try
            {
                // Still queued when the connection closed: release the fd without writing.
                if (_disposed)
                {
                    return;
                }

                // Non-blocking writes bounded by a deadline, so a reader that stops draining
                // cannot hold this thread, the fd and the payload forever.
                var flags = Fcntl(fd, FGetFl, 0);
                if (flags < 0 || (flags & ONonBlock) == 0 && Fcntl(fd, FSetFl, flags | ONonBlock) < 0)
                {
                    return;
                }

                fixed (byte* start = data)
                {
                    var written = 0;
                    while (written < data.Length)
                    {
                        var remaining = s_writeTimeout - Stopwatch.GetElapsedTime(acceptedAt);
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
                Interlocked.Decrement(ref _pendingWrites);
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
    private const int MsgNoSignal = 0x4000;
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

    [LibraryImport("libc", EntryPoint = "send", SetLastError = true)]
    private static unsafe partial nint SendBytes(int socket, byte* buffer, nuint length, int flags);

    [LibraryImport("libc", EntryPoint = "write", SetLastError = true)]
    private static unsafe partial nint Write(int fd, byte* buffer, nuint count);

    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static partial int Fcntl(int fd, int command, int argument);

    [LibraryImport("libc", EntryPoint = "close")]
    private static partial int Close(int fd);
}
