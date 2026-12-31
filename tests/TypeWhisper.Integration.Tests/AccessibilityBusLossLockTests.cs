// ReSharper disable AccessToDisposedClosure -- Dictate only runs while the scenario is awaited, before anything is disposed.
using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Tmds.DBus.Protocol;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.ActiveWindow;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Tests;
using Xunit;
using Xunit.Abstractions;

namespace TypeWhisper.Integration.Tests;

/// <summary>
///     Lock paste to the initial text field with the real AT-SPI client on a private bus that is lost,
///     restarted, slow or missing.
/// </summary>
public sealed class AccessibilityBusLossLockTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("tw-a11y-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [DBusDaemonFact]
    public Task ServiceRunning_PasswordField_Refuses() =>
        RunAsync(async (_, dictate, _) => AssertRefused(await dictate(null), "Dictation.LockedFieldGone"));

    [DBusDaemonFact]
    public Task BusRestartedBeforeTheDictation_PasswordField_Refuses() => RunAsync(async (bus, dictate, client) =>
    {
        await bus.StopAsync();
        await UntilAsync(() => !client.IsRunning);
        await bus.StartAsync();
        AssertRefused(await dictate(null));
    });

    [DBusDaemonFact]
    public Task BusRestarted_ReconnectsAndLocksTheFieldAgain() => RunAsync(async (bus, dictate, client) =>
    {
        await bus.StopAsync();
        await UntilAsync(() => !client.IsRunning);
        await bus.StartAsync();
        await UntilAsync(() => client.FocusTracking == AtSpiFocusTracking.Ready);
        Assert.Equal(1, (await dictate(null)).Pasted);
    }, password: false);

    [DBusDaemonFact]
    public Task BusStillGone_RefusesUntilItIsBack() => RunAsync(async (bus, dictate, client) =>
    {
        await bus.StopAsync();
        await UntilAsync(() => !client.IsRunning);
        AssertRefused(await dictate(null), "Dictation.LockedFieldServiceUnavailable");
        await bus.StartAsync();
        await UntilAsync(() => client.FocusTracking == AtSpiFocusTracking.Ready);
        Assert.Equal(1, (await dictate(null)).Pasted);
    }, password: false);

    // By then the focus may have moved, so the field it finds need not be the one the dictation started in.
    [DBusDaemonFact]
    public Task BusBackShortlyAfterTheStart_Refuses() => RunAsync(async (bus, dictate, client) =>
    {
        await bus.StopAsync();
        await UntilAsync(() => !client.IsRunning);
        AssertRefused(await dictate(async () =>
        {
            await bus.StartAsync();
            await UntilAsync(() => client.FocusTracking == AtSpiFocusTracking.Ready);
        }), "Dictation.LockedFieldServiceUnavailable");
    }, password: false);

    // A refused paste of such text normally puts the previous clipboard back.
    [DBusDaemonFact]
    public Task BusStillGone_MultilineTerminalText_StaysOnTheClipboard() => RunAsync(async (bus, dictate, client, fixture) =>
    {
        await fixture.InsertionPlatform.SetClipboardTextAsync("previous");
        await bus.StopAsync();
        await UntilAsync(() => !client.IsRunning);
        var result = await dictate(null);
        Assert.Equal((0, 0), (result.Typed, result.Pasted));
        Assert.Equal("first\nsecond", result.Clipboard?.Trim());
        Assert.Contains(Loc.Instance["Dictation.LockedFieldServiceUnavailable"], result.Feedback);
    }, app: "kitty", text: "first\nsecond");

    [DBusDaemonFact]
    public Task OnlyTheRegistryRestarted_PasswordField_Refuses() => RunAsync(async (bus, dictate, client) =>
    {
        await bus.RestartRegistryAsync();
        await UntilAsync(() => bus.FocusRegistrations == 1);
        Assert.True(client.IsRunning);
        AssertRefused(await dictate(null));
    });

    [DBusDaemonFact]
    public Task BusLostDuringTheDictation_Refuses() => RunAsync(async (bus, dictate, client) =>
        AssertRefused(await dictate(async () =>
        {
            await bus.StopAsync();
            await UntilAsync(() => !client.IsRunning);
        }), "Dictation.LockedFieldServiceUnavailable"), password: false);

    // The new bus hands out the same names, so the captured field seems to be there and focused.
    [DBusDaemonFact]
    public Task BusRestartedDuringTheDictation_Refuses() => RestartDuringTheDictationAsync(locked: true);

    [DBusDaemonFact]
    public Task BusRestartedDuringTheDictation_WithoutTheLock_Pastes() => RestartDuringTheDictationAsync(locked: false);

    private Task RestartDuringTheDictationAsync(bool locked) => RunAsync(async (bus, dictate, client) =>
    {
        var before = client.CurrentFocusedElement!.Value;
        var result = await dictate(async () =>
        {
            await bus.StopAsync();
            await UntilAsync(() => !client.IsRunning);
            await bus.StartAsync();
            await UntilAsync(() => client.FocusTracking == AtSpiFocusTracking.Ready);
        });
        var after = client.CurrentFocusedElement!.Value;
        Assert.Equal((before.BusName, before.ObjectPath), (after.BusName, after.ObjectPath));
        Assert.Null(await client.IsElementFocusedAsync(before));
        if (locked)
            AssertRefused(result, "Dictation.LockedFieldServiceUnavailable");
        else
            Assert.Equal(1, result.Pasted);
    }, password: false, locked: locked);

    // TypeWhisper has just started: correction learning is on, but the client is still connecting.
    [DBusDaemonFact]
    // ReSharper disable once ParameterOnlyUsedForPreconditionCheck.Local -- the check proves the client is still connecting.
    public Task ClientStillConnecting_Refuses() => RunAsync(async (bus, dictate, client) =>
    {
        Assert.False(client.IsRunning);
        AssertRefused(await dictate(null), "Dictation.LockedFieldServiceUnavailable");
        bus.Hold.TrySetResult();
    }, holdFirstRegistration: true);

    [DBusDaemonFact]
    public Task ClientConnectsShortlyAfterTheStart_LocksTheField() => RunAsync(async (bus, dictate, client) =>
        Assert.Equal(1, (await dictate(async () =>
        {
            Assert.False(client.IsRunning);
            bus.Hold.TrySetResult();
            await UntilAsync(() => client.IsRunning);
        })).Pasted), password: false, holdFirstRegistration: true);

    [Fact]
    public Task NeverHadAService_Pastes() => RunAsync(async (_, dictate, client) =>
    {
        Assert.Equal(1, (await dictate(null)).Pasted);
        Assert.Equal(AtSpiFocusTracking.Unavailable, client.FocusTracking);
    }, noService: true);

    [DBusDaemonFact]
    public Task OptedOut_DoesNotReconnect() => RunAsync(async (_, _, client, fixture) =>
    {
        var starts = 0;
        client.RunningChanged += () =>
        {
            if (client.IsRunning)
                Interlocked.Increment(ref starts);
        };
        fixture.Settings.Update(settings => settings with { TargetAppCorrectionLearningEnabled = false });
        await UntilAsync(() => !client.IsRunning);
        await Task.Delay(500);
        Assert.False(client.IsRunning);
        Assert.Equal(0, starts);
    });

    private static void AssertRefused(Result result, string? messageKey = null)
    {
        Assert.Equal(0, result.Typed);
        Assert.Equal(0, result.Pasted);
        Assert.Equal("dictated text ", result.Clipboard);
        if (messageKey is not null)
            Assert.Contains(Loc.Instance[messageKey], result.Feedback);
    }

    private sealed record Result(
        int Typed, int Pasted, string? Clipboard, IReadOnlyList<string?> Feedback);

    private Task RunAsync(
        Func<Bus, Func<Func<Task>?, Task<Result>>, AtSpiEventClient, Task> scenario,
        bool password = true,
        bool locked = true,
        bool holdFirstRegistration = false,
        bool noService = false
    ) => RunAsync((bus, dictate, client, _) => scenario(bus, dictate, client),
        password, locked, holdFirstRegistration, noService);

    private async Task RunAsync(
        Func<Bus, Func<Func<Task>?, Task<Result>>, AtSpiEventClient, OrchestratorCompositionFixture, Task> scenario,
        bool password = true,
        bool locked = true,
        bool holdFirstRegistration = false,
        bool noService = false,
        string app = "gedit",
        string text = "dictated text"
    )
    {
        await BoundedTest.RunAsync(async () =>
        {
            await using var bus = new Bus(Path.Join(_directory, "bus"), password);
            if (!holdFirstRegistration)
                bus.Hold.TrySetResult();
            if (!noService)
                await bus.StartAsync();

            using var client = new AtSpiEventClient(new NullErrorLog(), bus.Address);
            await using var fixture = new OrchestratorCompositionFixture(
                focusedApp: (app, "Sign in"), focusedWindowId: "sign-in", atSpiClient: client);
            fixture.Settings.Update(settings => settings with
            {
                LockPasteToFocusedField = locked,
                TargetAppCorrectionLearningEnabled = true,
            });
            if (noService)
                await fixture.Provider.GetRequiredService<TargetAppCorrectionLearningService>().LastListenTask!;
            else if (!holdFirstRegistration)
                await UntilAsync(() => client is { IsRunning: true, CurrentFocusedElement.ObjectPath: Bus.FieldPath });

            await scenario(bus, Dictate, client, fixture);
            return;

            async Task<Result> Dictate(Func<Task>? whileRecording)
            {
                var platform = fixture.InsertionPlatform;
                var pastedBefore = platform.PasteAttemptCount;
                var feedback = new ConcurrentQueue<string?>();
                fixture.Orchestrator.OverlayStateChanged += OnOverlay;
                fixture.Plugin.EnqueueText(text);
                output.WriteLine($"start: running={client.IsRunning} focus={client.CurrentFocusedElement?.ObjectPath}");
                var sessionId = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync());
                fixture.FeedNonSilentAudio();
                if (whileRecording is not null)
                    await whileRecording();
                var completed = fixture.WaitForResultAsync(sessionId);
                await BoundedTest.WaitAsync(fixture.Orchestrator.StopAsync());
                await BoundedTest.WaitAsync(completed);
                fixture.Orchestrator.OverlayStateChanged -= OnOverlay;

                var result = new Result(
                    platform.Typed.Count,
                    platform.PasteAttemptCount - pastedBefore,
                    platform.Clipboard,
                    [.. feedback]
                );
                output.WriteLine($"typed={result.Typed} pasted={result.Pasted} clipboard='{result.Clipboard}' feedback={string.Join('|', result.Feedback.Where(message => message is not null).Distinct())}");
                return result;

                void OnOverlay(object? _, DictationOverlayState state) => feedback.Enqueue(state.FeedbackText);
            }
        });
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 1000 && !condition(); i++)
            await Task.Delay(10);
        Assert.True(condition());
    }

    private sealed class NullErrorLog : IErrorLogService
    {
        public IReadOnlyList<ErrorLogEntry> Entries => [];
        public event Action? EntriesChanged { add { } remove { } }
        public void AddEntry(string message, string category = "general") { }
        public void ClearAll() { }
        public string ExportDiagnostics() => "";
    }

    // A dbus-daemon at a fixed address plus an accessibility registry whose only window has a focused text field.
    private sealed class Bus(string socket, bool password) : IAsyncDisposable
    {
        public const string FieldPath = "/org/a11y/atspi/accessible/field";
        private Process? _daemon;
        private Registry? _registry;

        public string Address => "unix:path=" + socket;
        public int FocusRegistrations => _registry?.FocusRegistrations ?? 0;
        public TaskCompletionSource Hold { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task StartAsync()
        {
            var config = socket + ".conf";
            await File.WriteAllTextAsync(config,
                """
                <!DOCTYPE busconfig PUBLIC "-//freedesktop//DTD D-Bus Bus Configuration 1.0//EN" "http://www.freedesktop.org/standards/dbus/1.0/busconfig.dtd">
                <busconfig><type>session</type><listen>unix:path=/tmp/unused</listen><auth>EXTERNAL</auth>
                <policy context="default"><allow send_destination="*" eavesdrop="true"/><allow eavesdrop="true"/><allow own="*"/></policy></busconfig>
                """);
            var start = new ProcessStartInfo("dbus-daemon") { RedirectStandardOutput = true };
            foreach (var argument in new[] { "--config-file=" + config, "--nofork", "--print-address=1", "--address=" + Address })
                start.ArgumentList.Add(argument);
            _daemon = Process.Start(start)!;
            Assert.False(string.IsNullOrEmpty(await _daemon.StandardOutput.ReadLineAsync()));
            _registry = await Registry.StartAsync(Address, Hold.Task, password);
        }

        public async Task StopAsync()
        {
            _daemon!.Kill();
            await _daemon.WaitForExitAsync();
            _daemon.Dispose();
            _daemon = null;
            _registry?.Dispose();
            _registry = null;
            File.Delete(socket);
        }

        public async Task RestartRegistryAsync()
        {
            _registry!.Dispose();
            _registry = await Registry.StartAsync(Address, Hold.Task, password);
        }

        public async ValueTask DisposeAsync()
        {
            Hold.TrySetResult();
            if (_daemon is not null)
                await StopAsync();
        }
    }

    private sealed class Registry(DBusConnection connection, Task hold, bool password) : IPathMethodHandler, IDisposable
    {
        private const string RootPath = "/org/a11y/atspi/accessible/root";
        private const string WindowPath = "/org/a11y/atspi/accessible/window";
        private const uint Active = 1u << 1;
        private const uint Editable = 1u << 7;
        private const uint Focused = 1u << 12;
        private int _focusRegistrations;

        public int FocusRegistrations => Volatile.Read(ref _focusRegistrations);
        public string Path => "/org/a11y/atspi";
        public bool HandlesChildPaths => true;

        public static async Task<Registry> StartAsync(string address, Task hold, bool password)
        {
            var bus = new DBusConnection(address);
            await bus.ConnectAsync();
            var registry = new Registry(bus, hold, password);
            bus.AddMethodHandler(registry);
            await bus.RequestNameAsync("org.a11y.atspi.Registry");
            return registry;
        }

        public void Dispose() => connection.Dispose();

        public async ValueTask HandleMethodAsync(MethodContext context)
        {
            var path = context.Request.PathAsString;
            switch (context.Request.MemberAsString)
            {
                case "RegisterEvent":
                    await hold;
                    Interlocked.Increment(ref _focusRegistrations);
                    using (var writer = context.CreateReplyWriter(""))
                        context.Reply(writer.CreateMessage());
                    break;
                case "GetChildren":
                    Reply(context, path switch { RootPath => WindowsParent, WindowsParent => WindowPath, WindowPath => Bus.FieldPath, _ => null });
                    break;
                case "GetState":
                    using (var writer = context.CreateReplyWriter("au"))
                    {
                        writer.WriteArray(new[] { path switch { WindowPath => Active, Bus.FieldPath => Focused | Editable, _ => 0u }, 0u });
                        context.Reply(writer.CreateMessage());
                    }
                    break;
                case "GetRole":
                    using (var writer = context.CreateReplyWriter("u"))
                    {
                        writer.WriteUInt32(path != Bus.FieldPath ? 23u : password ? 40u : 61u);
                        context.Reply(writer.CreateMessage());
                    }
                    break;
                default:
                    context.ReplyUnknownMethodError();
                    break;
            }
        }

        private const string WindowsParent = "/org/a11y/atspi/accessible/app";

        private void Reply(MethodContext context, string? child)
        {
            using var writer = context.CreateReplyWriter("a(so)");
            var array = writer.WriteArrayStart(DBusType.Struct);
            if (child is not null)
            {
                writer.WriteStructureStart();
                writer.WriteString(connection.UniqueName!);
                writer.WriteObjectPath(child);
            }

            writer.WriteArrayEnd(array);
            context.Reply(writer.CreateMessage());
        }
    }
}
