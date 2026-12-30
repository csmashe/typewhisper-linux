using System.Threading.Channels;
using Moq;
using Tmds.DBus.Protocol;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Linux.Services.ActiveWindow;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class AtSpiEventClientTextTests
{
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(5);

    private sealed class BlockingSubscriber : IDisposable
    {
        private readonly ManualResetEventSlim _unblock = new();
        private int _deliveries;
        public int Deliveries => Volatile.Read(ref _deliveries);
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void OnTextChanged(AtSpiElementRef _, AtSpiTextEdit? __)
        {
            Interlocked.Increment(ref _deliveries);
            Entered.TrySetResult();
            _unblock.Wait(TimeSpan.FromSeconds(20));
            Exited.TrySetResult();
        }

        public void Release() => _unblock.Set();
        public void Dispose() => _unblock.Dispose();
    }

    [DBusDaemonFact]
    public async Task LastReleaseDoesNotWaitForBlockedTextSubscriber()
    {
        using var bus = PrivateBus.Start();
        using var registry = await Registry.StartAsync(bus.Address);
        using var subscriber = new BlockingSubscriber();
        using var client = new AtSpiEventClient(Mock.Of<IErrorLogService>(), bus.Address);
        Assert.True(await client.EnsureStartedAsync());
        var permanent = await registry.NextFocusAsync();

        client.TextChanged += subscriber.OnTextChanged;
        using var lease = client.AcquireTextChangedEvents();
        await registry.NextTextAsync();
        registry.Emit("/field", "TextChanged", "insert");
        try
        {
            await subscriber.Entered.Task.WaitAsync(s_limit);
            // Correction learning can release the lease under a lock the subscriber needs.
            await Task.Run(lease.Dispose).WaitAsync(s_limit);
            Assert.False(subscriber.Exited.Task.IsCompleted);
            registry.Emit("/late", "TextChanged", "insert");
        }
        finally
        {
            subscriber.Release();
        }

        await subscriber.Exited.Task.WaitAsync(s_limit);
        await registry.WaitForOnlyAsync(permanent);
        Assert.Equal(1, subscriber.Deliveries);
    }

    [DBusDaemonFact]
    public async Task RepeatedEditsRenewTextListenerAndLeaveOnlyFocusWhileIdle()
    {
        using var bus = PrivateBus.Start();
        using var registry = await Registry.StartAsync(bus.Address);
        using var client = new AtSpiEventClient(Mock.Of<IErrorLogService>(), bus.Address);
        var edits = Channel.CreateUnbounded<AtSpiElementRef>();
        var focus = Channel.CreateUnbounded<AtSpiElementRef>();
        AtSpiTextEdit? lastEdit = null;
        client.TextChanged += (element, edit) =>
        {
            lastEdit = edit;
            edits.Writer.TryWrite(element);
        };
        client.FocusChanged += element => focus.Writer.TryWrite(element);

        Assert.True(await client.EnsureStartedAsync());
        var permanent = await registry.NextFocusAsync();
        Assert.False(registry.HasPendingText);
        for (var cycle = 0; cycle < 4; cycle++)
        {
            var path = "/field" + cycle;
            var paste = client.AcquireTextChangedEvents();
            using (client.AcquireTextChangedEvents())
            {
                var listener = await registry.NextTextAsync();
                paste.Dispose();
                paste.Dispose();
                registry.Emit(path, "TextChanged", "insert", "typed");
                Assert.Equal(path, (await NextAsync(edits)).ObjectPath);
                Assert.Equal(new AtSpiTextEdit(IsInsertion: true, Offset: 1, "typed"), lastEdit);
                Assert.NotEqual(permanent, listener);
            }

            await registry.WaitForOnlyAsync(permanent);
            // A toolkit may still broadcast for another accessibility client.
            registry.Emit(path, "TextChanged", "insert");
            registry.Emit(path, "StateChanged", "focused");
            Assert.Equal(path, (await NextAsync(focus)).ObjectPath);
            Assert.False(edits.Reader.TryRead(out _));
            Assert.False(registry.HasPendingText);
        }

        await client.StopAsync();
        await registry.WaitForOnlyAsync();
    }

    [DBusDaemonFact]
    public async Task ExistingLeaseSurvivesReconnectAndRegistryReplacement()
    {
        using var bus = PrivateBus.Start();
        using var client = new AtSpiEventClient(Mock.Of<IErrorLogService>(), bus.Address);
        using var lease = client.AcquireTextChangedEvents();
        string permanent;
        string listener;
        using (var registry = await Registry.StartAsync(bus.Address))
        {
            await registry.WaitForOnlyAsync();
            Assert.True(await client.EnsureStartedAsync());
            await registry.NextFocusAsync();
            await registry.NextTextAsync();
            await client.StopAsync();
            await registry.WaitForOnlyAsync();

            Assert.True(await client.EnsureStartedAsync());
            permanent = await registry.NextFocusAsync();
            listener = await registry.NextTextAsync();
        }

        using var replacement = await Registry.StartAsync(bus.Address);
        Assert.Equal(permanent, await replacement.NextFocusAsync());
        var renewed = await replacement.NextTextAsync();
        Assert.NotEqual(listener, renewed);
        await replacement.WaitForOnlyAsync(permanent, renewed);

        await client.StopAsync();
        await replacement.WaitForOnlyAsync();
    }

    [DBusDaemonFact]
    public async Task DisposingClientDisconnectsBothListenersEvenWithLiveLease()
    {
        using var bus = PrivateBus.Start();
        using var registry = await Registry.StartAsync(bus.Address);
        var client = new AtSpiEventClient(Mock.Of<IErrorLogService>(), bus.Address);
        using var lease = client.AcquireTextChangedEvents();
        using (client)
        {
            Assert.True(await client.EnsureStartedAsync());
            await registry.NextFocusAsync();
            await registry.NextTextAsync();
        }

        await registry.WaitForOnlyAsync();
    }

    [DBusDaemonFact]
    public async Task FailedRegistrationDisconnectsBeforeRetryingALiveLease()
    {
        using var bus = PrivateBus.Start();
        using var registry = await Registry.StartAsync(bus.Address);
        using var client = new AtSpiEventClient(Mock.Of<IErrorLogService>(), bus.Address);
        Assert.True(await client.EnsureStartedAsync());
        var permanent = await registry.NextFocusAsync();

        registry.RejectNextText = true;
        using (client.AcquireTextChangedEvents())
        {
            var rejected = await registry.NextTextAsync();
            var retry = await registry.NextTextAsync();
            Assert.NotEqual(rejected, retry);
            await registry.WaitForOnlyAsync(permanent, retry);
        }

        await registry.WaitForOnlyAsync(permanent);
    }

    private static Task<T> NextAsync<T>(Channel<T> channel) =>
        channel.Reader.ReadAsync().AsTask().WaitAsync(s_limit);

    // Count real bus connections. A successful DeregisterEvent reply is not proof of
    // removal on at-spi2-core 2.60, but a vanished unique name cannot stay registered.
    private sealed class Registry(DBusConnection connection) : IPathMethodHandler, IDisposable
    {
        private readonly Channel<string> _focus = Channel.CreateUnbounded<string>();
        private readonly Channel<string> _text = Channel.CreateUnbounded<string>();

        public string Path => "/org/a11y/atspi/registry";
        public bool HandlesChildPaths => false;
        public volatile bool RejectNextText;
        public bool HasPendingText => _text.Reader.TryPeek(out _);
        public Task<string> NextFocusAsync() => NextAsync(_focus);
        public Task<string> NextTextAsync() => NextAsync(_text);
        public void Dispose() => connection.Dispose();

        public static async Task<Registry> StartAsync(string address)
        {
            var bus = new DBusConnection(address);
            try
            {
                await bus.ConnectAsync();
                var registry = new Registry(bus);
                bus.AddMethodHandler(registry);
                await bus.RequestNameAsync("org.a11y.atspi.Registry");
                return registry;
            }
            catch
            {
                bus.Dispose();
                throw;
            }
        }

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            var request = context.Request;
            if (request.MemberAsString != "RegisterEvent")
            {
                context.ReplyUnknownMethodError();
                return ValueTask.CompletedTask;
            }

            switch (request.GetBodyReader().ReadString())
            {
                case "object:state-changed:focused":
                    _focus.Writer.TryWrite(request.SenderAsString!);
                    break;
                case "object:text-changed":
                    _text.Writer.TryWrite(request.SenderAsString!);
                    if (RejectNextText)
                    {
                        RejectNextText = false;
                        context.ReplyError("org.freedesktop.DBus.Error.Failed", "Synthetic registration failure");
                        return ValueTask.CompletedTask;
                    }

                    break;
            }

            using var writer = context.CreateReplyWriter("");
            context.Reply(writer.CreateMessage());
            return ValueTask.CompletedTask;
        }

        public void Emit(string path, string member, string detail, string? text = null)
        {
            using var writer = connection.GetMessageWriter();
            writer.WriteSignalHeader(null, path, "org.a11y.atspi.Event.Object", member, text is null ? "si" : "siiv");
            writer.WriteString(detail);
            writer.WriteInt32(1);
            if (text is not null)
            {
                writer.WriteInt32(text.Length);
                writer.WriteVariantString(text);
            }

            connection.TrySendMessage(writer.CreateMessage());
        }

        public async Task WaitForOnlyAsync(params string[] expected)
        {
            using var timeout = new CancellationTokenSource(s_limit);
            while (true)
            {
                MessageBuffer request;
                using (var writer = connection.GetMessageWriter())
                {
                    writer.WriteMethodCallHeader(
                        destination: "org.freedesktop.DBus",
                        path: "/org/freedesktop/DBus",
                        @interface: "org.freedesktop.DBus",
                        member: "ListNames"
                    );
                    request = writer.CreateMessage();
                }

                var names = await connection.CallMethodAsync(request, static (m, _) => m.GetBodyReader().ReadArrayOfString())
                    .WaitAsync(timeout.Token);
                var clients = names.Where(name => name.StartsWith(':') && name != connection.UniqueName);
                if (clients.Order().SequenceEqual(expected.Order()))
                    return;

                await Task.Delay(10, timeout.Token);
            }
        }
    }
}
