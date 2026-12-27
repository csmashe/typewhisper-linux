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
        var tray = new TrayIconService(runner);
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

        var call = Assert.Single(notifier.Invocations);
        Assert.Equal("gdbus", call.FileName);
        Assert.Contains("org.freedesktop.Notifications.Notify", call.Args);
        Assert.Contains(Loc.Instance["Recorder.ApiStartedTitle"], call.Args);
        Assert.Contains(Loc.Instance["Recorder.ApiStartedBody"], call.Args);
    }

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
