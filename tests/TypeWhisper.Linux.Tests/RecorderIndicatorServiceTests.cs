using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class RecorderIndicatorServiceTests : IDisposable
{
    private readonly string _directory = TestPaths.CreateTempDirectory("TypeWhisper.RecorderIndicatorServiceTests");

    public void Dispose() => TestPaths.DeleteDirectory(_directory);

    private static AudioRecordingService Audio() => new(_ => { }, () => 0, () => { });

    private static TrayIconService Tray()
    {
        var runner = new FakeProcessRunner();
        runner.RespondWith((file, _) => file == "gdbus", "(<true>,)\n");
        var tray = new TrayIconService(runner, _ => Task.FromResult(true));
        tray.Initialize();
        return tray;
    }

    [Fact]
    public async Task Tray_mark_shows_only_while_the_recorder_captures_audio()
    {
        using var audio = Audio();
        using var recorder = new RecorderService(audio, RecorderServiceTests.Settings(), _directory);
        using var tray = Tray();
        using var sut = new RecorderIndicatorService(recorder, tray, new FakeProcessRunner(), action => action());
        sut.Initialize();
        Assert.False(tray.IsRecorderMarkShown);

        Assert.True(await recorder.StartAsync());
        Assert.True(tray.IsRecorderMarkShown);

        await recorder.PauseAsync();
        Assert.False(tray.IsRecorderMarkShown);

        await recorder.ResumeAsync();
        Assert.True(tray.IsRecorderMarkShown);

        audio.ProcessAudioBufferForTest([0.1f, -0.1f]);
        Assert.NotNull(await recorder.StopAsync());
        Assert.False(tray.IsRecorderMarkShown);
    }

    [Fact]
    public async Task A_recording_started_through_the_api_is_announced()
    {
        using var audio = Audio();
        using var recorder = new RecorderService(audio, RecorderServiceTests.Settings(), _directory);
        using var tray = Tray();
        var notifier = new FakeProcessRunner();
        using var sut = new RecorderIndicatorService(recorder, tray, notifier, action => action());
        sut.Initialize();

        Assert.True(await recorder.StartAsync(RecorderStartSource.Api));

        var call = Assert.Single(notifier.Invocations, item => IsNotify(item.FileName, item.Args));
        Assert.Equal("gdbus", call.FileName);
        Assert.Contains("org.freedesktop.Notifications.Notify", call.Args);
        Assert.Contains(Loc.Instance["Recorder.ApiStartedTitle"], call.Args);
        Assert.Contains(Loc.Instance["Recorder.ApiStartedBody"], call.Args);
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("stop")]
    [InlineData("dispose")]
    public async Task Api_notice_closes_once_when_capture_ends(string transition)
    {
        using var audio = Audio();
        using var recorder = new RecorderService(audio, RecorderServiceTests.Settings(), _directory);
        using var tray = Tray();
        var runner = new FakeProcessRunner();
        runner.RespondWith(IsOwnerLookup, "(':1.12',)");
        runner.RespondWith(IsNotify, "(uint32 4294967295,)\n");
        using (var sut = new RecorderIndicatorService(recorder, tray, runner, action => action()))
        {
            sut.Initialize();
            Assert.True(await recorder.StartAsync(RecorderStartSource.Api));
            audio.ProcessAudioBufferForTest([0.1f, -0.1f]);
            switch (transition)
            {
                case "pause":
                    await recorder.PauseAsync();
                    Assert.Single(runner.Invocations, IsClose);
                    await recorder.ResumeAsync();
                    await recorder.StopAsync();
                    break;
                case "stop":
                    await recorder.StopAsync();
                    Assert.Single(runner.Invocations, IsClose);
                    break;
                case "dispose":
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(transition));
            }
        }

        var close = Assert.Single(runner.Invocations, IsClose);
        Assert.Equal("4294967295", close.Args[8]);
        Assert.Equal(TimeSpan.FromSeconds(3), close.Timeout);
        Assert.Equal(3, runner.Invocations.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_notice_id_is_closed_even_after_resume_or_disposal(bool dispose)
    {
        using var audio = Audio();
        using var recorder = new RecorderService(audio, RecorderServiceTests.Settings(), _directory);
        using var tray = Tray();
        var runner = new FakeProcessRunner();
        runner.RespondWith(IsOwnerLookup, "(':1.12',)");
        var first = HoldNotify(runner);
        var sut = new RecorderIndicatorService(recorder, tray, runner, _ => { });
        using (sut)
        {
            sut.Initialize();
            Assert.True(await recorder.StartAsync(RecorderStartSource.Api));
            Assert.True(first.Launched.IsSet);
            if (!dispose)
            {
                await recorder.PauseAsync();
                await recorder.ResumeAsync();
                first.ExitWith(stdout: "(uint32 41,)");
                await sut.PendingCloses.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Single(runner.InvocationsSnapshot(), IsClose);
            }
        }

        if (dispose)
        {
            first.ExitWith(stdout: "(uint32 41,)");
            await sut.PendingCloses.WaitAsync(TimeSpan.FromSeconds(3));
        }
        Assert.Equal("41", Assert.Single(runner.InvocationsSnapshot(), IsClose).Args[8]);
    }

    [Fact]
    public async Task A_late_result_cannot_replace_the_next_recordings_notice()
    {
        using var audio = Audio();
        using var recorder = new RecorderService(audio, RecorderServiceTests.Settings(), _directory);
        using var tray = Tray();
        var runner = new FakeProcessRunner();
        runner.RespondWith(IsOwnerLookup, "(':1.12',)");
        var first = HoldNotify(runner);
        runner.RespondWith(IsNotify, "(uint32 82,)");
        using var sut = new RecorderIndicatorService(recorder, tray, runner, action => action());
        sut.Initialize();

        Assert.True(await recorder.StartAsync(RecorderStartSource.Api));
        Assert.True(first.Launched.IsSet);
        await recorder.StopAsync();
        Assert.True(await recorder.StartAsync(RecorderStartSource.Api));
        first.ExitWith(stdout: "(uint32 41,)");
        await sut.PendingCloses.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("41", Assert.Single(runner.InvocationsSnapshot(), IsClose).Args[8]);
        Assert.True(tray.IsRecorderMarkShown);

        await recorder.StopAsync();

        Assert.Equal(["41", "82"], runner.InvocationsSnapshot().Where(IsClose).Select(call => call.Args[8]));
    }

    [Fact]
    public async Task Shutdown_drains_both_the_active_notice_and_an_earlier_pending_id()
    {
        using var audio = Audio();
        using var recorder = new RecorderService(audio, RecorderServiceTests.Settings(), _directory);
        using var tray = Tray();
        var runner = new FakeProcessRunner();
        runner.RespondWith(IsOwnerLookup, "(':1.12',)");
        var first = HoldNotify(runner);
        runner.RespondWith(IsNotify, "(uint32 82,)");
        using var sut = new RecorderIndicatorService(recorder, tray, runner, action => action());
        sut.Initialize();
        var services = new Moq.Mock<IServiceProvider>();
        services.Setup(provider => provider.GetService(typeof(RecorderIndicatorService))).Returns(sut);

        Assert.True(await recorder.StartAsync(RecorderStartSource.Api));
        await recorder.StopAsync();
        Assert.True(await recorder.StartAsync(RecorderStartSource.Api));
        try
        {
            var shutdown = App.TearDownAsync(services.Object);
            Assert.False(shutdown.IsCompleted);
            Assert.Equal("82", Assert.Single(runner.InvocationsSnapshot(), IsClose).Args[8]);

            first.ExitWith(stdout: "(uint32 41,)");
            await shutdown.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(["82", "41"], runner.InvocationsSnapshot().Where(IsClose).Select(call => call.Args[8]));
        }
        finally
        {
            first.TryExitWith();
            App.ResetShutdownDisposalDecisionForTests();
        }
    }

    [Theory]
    [InlineData(0, "(uint32 0,)")]
    [InlineData(0, "(uint32 4294967296,)")]
    [InlineData(0, "unrelated uint32 27")]
    [InlineData(1, "(uint32 27,)")]
    public async Task Failed_or_malformed_replies_never_close_an_unrelated_notice(int exitCode, string output)
    {
        using var audio = Audio();
        using var recorder = new RecorderService(audio, RecorderServiceTests.Settings(), _directory);
        using var tray = Tray();
        var runner = new FakeProcessRunner { Default = new ProcessRunResult(true, false, exitCode, output, "") };
        runner.RespondWith(IsOwnerLookup, "(':1.12',)");
        using var sut = new RecorderIndicatorService(recorder, tray, runner, action => action());
        sut.Initialize();
        Assert.True(await recorder.StartAsync(RecorderStartSource.Api));
        await recorder.StopAsync();

        Assert.Single(runner.Invocations, call => IsNotify(call.FileName, call.Args));
        Assert.DoesNotContain(runner.Invocations, IsClose);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reused_id_after_daemon_restart_is_closed_only_on_its_original_owner(bool delayed)
    {
        using var audio = Audio();
        using var recorder = new RecorderService(audio, RecorderServiceTests.Settings(), _directory);
        using var tray = Tray();
        var runner = new FakeProcessRunner();
        var first = delayed ? HoldNotify(runner) : null;
        var lookups = 0;
        runner.RespondWith((file, args) => IsOwnerLookup(file, args) && Interlocked.Increment(ref lookups) == 1, "(':1.12',)\n");
        runner.RespondWith(IsOwnerLookup, "(':1.99',)");
        runner.RespondWith(IsNotify, "(uint32 41,)");
        using var sut = new RecorderIndicatorService(recorder, tray, runner, action => action());
        sut.Initialize();

        Assert.True(await recorder.StartAsync(RecorderStartSource.Api));
        await recorder.StopAsync();
        Assert.True(await recorder.StartAsync(RecorderStartSource.Api));
        if (first is not null)
        {
            Assert.True(first.Launched.IsSet);
            first.ExitWith(stdout: "(uint32 41,)");
            await sut.PendingCloses.WaitAsync(TimeSpan.FromSeconds(3));
        }

        Assert.Equal(":1.12", Assert.Single(runner.InvocationsSnapshot(), IsClose).Args[3]);
        await recorder.StopAsync();
        await sut.PendingCloses.WaitAsync(TimeSpan.FromSeconds(3));

        var calls = runner.InvocationsSnapshot();
        Assert.Equal([":1.12", ":1.99"], calls.Where(IsClose).Select(call => call.Args[3]));
        Assert.Equal([":1.12", ":1.99"], calls.Where(call => IsNotify(call.FileName, call.Args)).Select(call => call.Args[3]));
        Assert.All(calls.Where(IsClose), call => Assert.Equal("41", call.Args[8]));
    }

    [Theory]
    [InlineData("('org.freedesktop.Notifications',)")]
    [InlineData("(':1.42 extra',)")]
    [InlineData("")]
    [InlineData(null)]
    public async Task Unknown_owner_allows_a_notification_but_never_a_blind_close(string? reply)
    {
        using var audio = Audio();
        using var recorder = new RecorderService(audio, RecorderServiceTests.Settings(), _directory);
        using var tray = Tray();
        var runner = new FakeProcessRunner();
        if (reply is null)
            runner.FailWhen(IsOwnerLookup);
        else
            runner.RespondWith(IsOwnerLookup, reply);
        runner.RespondWith(IsNotify, "(uint32 41,)");
        using var sut = new RecorderIndicatorService(recorder, tray, runner, action => action());
        sut.Initialize();

        Assert.True(await recorder.StartAsync(RecorderStartSource.Api));
        await recorder.StopAsync();
        await sut.PendingCloses.WaitAsync(TimeSpan.FromSeconds(3));

        var calls = runner.InvocationsSnapshot();
        var notice = Assert.Single(calls, call => IsNotify(call.FileName, call.Args));
        Assert.Equal("org.freedesktop.Notifications", notice.Args[3]);
        Assert.Equal("8000", notice.Args[^1]);
        Assert.DoesNotContain(calls, IsClose);
    }

    private static bool IsOwnerLookup(string file, IReadOnlyList<string> args) =>
        file == "gdbus" && args is ["call", "--session", "--dest", "org.freedesktop.DBus",
            "--object-path", "/org/freedesktop/DBus", "--method", "org.freedesktop.DBus.GetNameOwner",
            "org.freedesktop.Notifications"];

    private static bool IsNotify(string file, IReadOnlyList<string> args) =>
        file == "gdbus" && args[7] == "org.freedesktop.Notifications.Notify";

    private static bool IsClose(FakeProcessRunner.Invocation call) =>
        call.FileName == "gdbus" && call.Args[7] == "org.freedesktop.Notifications.CloseNotification";

    private static FakeProcessRunner.HeldCommand HoldNotify(FakeProcessRunner runner) =>
        runner.Hold([
            "call", "--session", "--dest", ":1.12", "--object-path",
            "/org/freedesktop/Notifications", "--method", "org.freedesktop.Notifications.Notify", "--",
            "TypeWhisper", "0", RecordingNotificationService.ResolveIconPath(),
            Loc.Instance["Recorder.ApiStartedTitle"], Loc.Instance["Recorder.ApiStartedBody"], "[]", "{}", "-1",
        ]);

    [Fact]
    public async Task A_recording_started_in_the_app_is_not_announced()
    {
        using var audio = Audio();
        using var recorder = new RecorderService(audio, RecorderServiceTests.Settings(), _directory);
        using var tray = Tray();
        var notifier = new FakeProcessRunner();
        using var sut = new RecorderIndicatorService(recorder, tray, notifier, action => action());
        sut.Initialize();

        Assert.True(await recorder.StartAsync());

        Assert.Empty(notifier.Invocations);
        Assert.True(tray.IsRecorderMarkShown);
    }
}
