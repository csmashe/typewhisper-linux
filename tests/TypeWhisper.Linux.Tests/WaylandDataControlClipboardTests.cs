using System.Net.Sockets;
using System.Text;
using TypeWhisper.Linux.Services.Insertion;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class WaylandDataControlClipboardTests
{
    private static readonly TimeSpan s_testTimeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task TrySetAsync_restores_when_the_compositor_accepts_the_selection()
    {
        using var compositor = FakeCompositor.Start();

        var result = await WaylandDataControlClipboard.TrySetAsync(
            compositor.Path,
            [new ClipboardFormatData("text/html", "<p>previous</p>"u8.ToArray())],
            () => Task.FromResult<bool?>(true)
        ).WaitAsync(s_testTimeout);

        Assert.Equal(RichClipboardRestoreResult.Restored, result);
        // Restored can follow an unanswered sync, so wait for the compositor to see the claim.
        await compositor.SetSelectionSeen.WaitAsync(s_testTimeout);
    }

    [Fact]
    public async Task TrySetAsync_fails_when_the_compositor_stops_accepting_connections()
    {
        var directory = Directory.CreateTempSubdirectory("typewhisper-wayland-").FullName;
        var path = Path.Join(directory, "wayland-test");
        try
        {
            // A backlog of 0 holds one pending connection; the filler takes it, so the next connect waits.
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(path));
            listener.Listen(0);
            using var filler = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await filler.ConnectAsync(new UnixDomainSocketEndPoint(path));
            var ownershipChecked = false;

            var result = await WaylandDataControlClipboard.TrySetAsync(
                path,
                [new ClipboardFormatData("text/html", "<p>previous</p>"u8.ToArray())],
                () =>
                {
                    ownershipChecked = true;
                    return Task.FromResult<bool?>(true);
                }
            ).WaitAsync(s_testTimeout);

            Assert.Equal(RichClipboardRestoreResult.Failed, result);
            Assert.False(ownershipChecked);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task TrySetAsync_fails_when_the_compositor_stops_reading_the_offer_list()
    {
        // Far more offers than the socket buffers hold, so the sends block once reading stops.
        var formats = Enumerable.Range(0, 4000)
            .Select(i => new ClipboardFormatData($"application/x-test-{i}-{new string('x', 1000)}", [1]))
            .ToList();
        using var compositor = FakeCompositor.Start(stopReadingAfterDiscovery: true);

        var result = await WaylandDataControlClipboard.TrySetAsync(
            compositor.Path,
            formats,
            () => Task.FromResult<bool?>(true)
        ).WaitAsync(s_testTimeout);

        Assert.True(compositor.StoppedReading);
        Assert.Equal(RichClipboardRestoreResult.Failed, result);
    }

    [Fact]
    public async Task TrySetAsync_reports_a_newer_copy_that_replaces_the_selection_after_the_claim()
    {
        using var compositor = FakeCompositor.Start(cancelOnSetSelection: true);

        var result = await WaylandDataControlClipboard.TrySetAsync(
            compositor.Path,
            [new ClipboardFormatData("text/html", "<p>previous</p>"u8.ToArray())],
            () => Task.FromResult<bool?>(true)
        ).WaitAsync(s_testTimeout);

        Assert.Equal(RichClipboardRestoreResult.Superseded, result);
    }

    [Fact]
    public async Task TrySetAsync_reports_an_unknown_ownership_check_without_claiming()
    {
        using var compositor = FakeCompositor.Start();

        var result = await WaylandDataControlClipboard.TrySetAsync(
            compositor.Path,
            [new ClipboardFormatData("text/html", "<p>previous</p>"u8.ToArray())],
            () => Task.FromResult<bool?>(null)
        ).WaitAsync(s_testTimeout);

        Assert.Equal(RichClipboardRestoreResult.OwnershipUnknown, result);
        Assert.False(compositor.SawSetSelection);
    }

    // Answers just enough of the data-control protocol for one client.
    private sealed class FakeCompositor : IDisposable
    {
        private readonly bool _cancelOnSetSelection;
        private readonly string _directory;
        private readonly Lock _gate = new();
        private readonly TaskCompletionSource _setSelection = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Socket _listener;
        private readonly bool _stopReadingAfterDiscovery;
        private Socket? _client;
        private bool _disposed;

        private FakeCompositor(bool stopReadingAfterDiscovery, bool cancelOnSetSelection)
        {
            _stopReadingAfterDiscovery = stopReadingAfterDiscovery;
            _cancelOnSetSelection = cancelOnSetSelection;
            _directory = Directory.CreateTempSubdirectory("typewhisper-wayland-").FullName;
            Path = System.IO.Path.Join(_directory, "wayland-test");
            _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            _listener.Bind(new UnixDomainSocketEndPoint(Path));
            _listener.Listen(1);
        }

        public string Path { get; }
        public bool StoppedReading { get; private set; }
        public bool SawSetSelection => SetSelectionSeen.IsCompleted;
        public Task SetSelectionSeen => _setSelection.Task;

        public static FakeCompositor Start(bool stopReadingAfterDiscovery = false, bool cancelOnSetSelection = false)
        {
            var compositor = new FakeCompositor(stopReadingAfterDiscovery, cancelOnSetSelection);
            new Thread(compositor.Serve) { IsBackground = true }.Start();
            return compositor;
        }

        public void Dispose()
        {
            Socket? client;
            lock (_gate)
            {
                _disposed = true;
                client = _client;
            }

            client?.Dispose();
            _listener.Dispose();
            Directory.Delete(_directory, true);
        }

        private void Serve()
        {
            try
            {
                var client = _listener.Accept();
                // A connection accepted after teardown began would otherwise wait in Receive forever.
                lock (_gate)
                {
                    if (_disposed)
                    {
                        client.Dispose();
                        return;
                    }

                    _client = client;
                }

                uint registry = 0, manager = 0, source = 0, device = 0;
                while (TryReadMessage(out var objectId, out var opcode, out var body))
                {
                    var firstArg = body.Length >= 4 ? BitConverter.ToUInt32(body, 0) : 0;
                    // ReSharper disable once ConvertIfStatementToSwitchStatement -- most ids are learned at runtime, so a switch would be all guards
                    if (objectId == 1 && opcode == 1) // wl_display.get_registry
                    {
                        registry = firstArg;
                        SendMessage(registry, 0, Global(1, "ext_data_control_manager_v1"));
                        SendMessage(registry, 0, Global(2, "wl_seat"));
                    }
                    else if (objectId == 1 && opcode == 0) // wl_display.sync
                    {
                        SendMessage(firstArg, 0, BitConverter.GetBytes(0u));
                        // ReSharper disable once InvertIf -- the stop is the special case; a continue guard would hide it
                        if (_stopReadingAfterDiscovery && manager == 0)
                        {
                            StoppedReading = true;
                            return;
                        }
                    }
                    else if (objectId == registry && opcode == 0 && firstArg == 1) // bind the manager
                    {
                        manager = BitConverter.ToUInt32(body, body.Length - 4);
                    }
                    else if (objectId == manager && opcode == 0) // create_data_source
                    {
                        source = firstArg;
                    }
                    else if (objectId == manager && opcode == 1) // get_data_device
                    {
                        device = firstArg;
                    }
                    else if (objectId == device && opcode == 0) // set_selection
                    {
                        _setSelection.TrySetResult();
                        if (_cancelOnSetSelection)
                        {
                            SendMessage(source, 1, []); // source.cancelled
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                // The test closed the connection.
            }
        }

        private bool TryReadMessage(out uint objectId, out ushort opcode, out byte[] body)
        {
            objectId = 0;
            opcode = 0;
            body = [];
            var header = new byte[8];
            if (!TryReceiveExactly(header))
            {
                return false;
            }

            objectId = BitConverter.ToUInt32(header, 0);
            var sizeAndOpcode = BitConverter.ToUInt32(header, 4);
            opcode = (ushort)(sizeAndOpcode & 0xFFFF);
            body = new byte[(sizeAndOpcode >> 16) - 8];
            return TryReceiveExactly(body);
        }

        private bool TryReceiveExactly(byte[] buffer)
        {
            var received = 0;
            while (received < buffer.Length)
            {
                var count = _client!.Receive(buffer, received, buffer.Length - received, SocketFlags.None);
                if (count == 0)
                {
                    return false;
                }

                received += count;
            }

            return true;
        }

        private void SendMessage(uint objectId, ushort opcode, byte[] body)
        {
            var message = new byte[8 + body.Length];
            BitConverter.GetBytes(objectId).CopyTo(message, 0);
            BitConverter.GetBytes(((uint)message.Length << 16) | opcode).CopyTo(message, 4);
            body.CopyTo(message, 8);
            _client!.Send(message);
        }

        // wl_registry.global: name, interface, version.
        private static byte[] Global(uint name, string iface)
        {
            var text = Encoding.UTF8.GetBytes(iface);
            var padded = (text.Length + 1 + 3) & ~3;
            var body = new byte[4 + 4 + padded + 4];
            BitConverter.GetBytes(name).CopyTo(body, 0);
            BitConverter.GetBytes((uint)text.Length + 1).CopyTo(body, 4);
            text.CopyTo(body, 8);
            BitConverter.GetBytes(1u).CopyTo(body, 8 + padded);
            return body;
        }
    }
}
