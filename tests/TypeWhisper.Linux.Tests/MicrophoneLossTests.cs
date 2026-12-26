using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class MicrophoneLossTests : IDisposable
{
    private static readonly CaptureSource s_mic = new("51", "usb-mic", "USB Microphone", false);
    private static readonly CaptureSource s_otherMic = new("60", "laptop-mic", "Laptop Microphone", false);
    private static readonly CaptureSource s_monitor = new("33", "speakers.monitor", "Monitor of Speakers", true);

    private readonly string _directory = TestPaths.CreateTempDirectory("TypeWhisper.MicrophoneLossTests");
    private long _samples;

    public void Dispose() => TestPaths.DeleteDirectory(_directory);

    private static CaptureSources Sources(CaptureSource? current, params CaptureSource[] all) => new(all, current);

    // One check with audio still arriving.
    private MicrophoneLoss? Frames(MicrophoneLossDetector detector, CaptureSources? sources = null)
    {
        _samples += 16000;
        detector.Observe(_samples, sources);
        return detector.Loss;
    }

    private MicrophoneLoss? NoFrames(MicrophoneLossDetector detector, CaptureSources? sources = null)
    {
        detector.Observe(_samples, sources);
        return detector.Loss;
    }

    private MicrophoneLossDetector Recording()
    {
        var detector = new MicrophoneLossDetector();
        Assert.Null(Frames(detector, Sources(s_mic, s_monitor, s_mic)));
        return detector;
    }

    [Fact]
    public void RemovedSource_IsReportedWithItsReplacementUntilItReturns()
    {
        var detector = Recording();
        var fallback = Sources(s_monitor, s_monitor);

        Assert.Null(Frames(detector, fallback));
        Assert.True(detector.NeedsSources);
        Assert.Equal(new MicrophoneLoss("usb-mic", "Monitor of Speakers"), Frames(detector, fallback));
        Assert.False(detector.NeedsSources);
        Assert.NotNull(Frames(detector));

        // Replugged, but the stream has not moved back yet.
        var returned = s_mic with { Index = "72" };
        Assert.NotNull(Frames(detector, Sources(s_monitor, s_monitor, returned)));
        Assert.Null(Frames(detector, Sources(returned, s_monitor, returned)));
    }

    [Fact]
    public void RemovedSourceWithoutFallback_IsReportedWithoutReplacement()
    {
        var detector = Recording();
        NoFrames(detector, Sources(null, s_monitor));
        Assert.Equal(new MicrophoneLoss("usb-mic", null), NoFrames(detector, Sources(null, s_monitor)));
    }

    [Fact]
    public void StoppedFrames_AreReportedWithoutSoundServerAnswersAndClearWhenTheyResume()
    {
        var detector = new MicrophoneLossDetector();
        Assert.Null(Frames(detector));
        for (var check = 0; check < 9; check++)
        {
            Assert.Null(NoFrames(detector));
        }

        Assert.Equal(new MicrophoneLoss(null, null), NoFrames(detector));
        Assert.Null(Frames(detector));
    }

    [Fact]
    public void StoppedFramesFromADetachedStream_AreALossWhileTheSourceStillExists()
    {
        var detector = Recording();
        var detached = Sources(null, s_monitor, s_mic);
        Assert.Null(NoFrames(detector, detached));
        Assert.Null(NoFrames(detector, detached));
        Assert.Equal(new MicrophoneLoss("usb-mic", null), NoFrames(detector, detached));
    }

    [Fact]
    public void SlowStart_IsNotALoss()
    {
        var detector = new MicrophoneLossDetector();
        for (var check = 0; check < 20; check++)
        {
            Assert.Null(NoFrames(detector, Sources(null, s_monitor)));
        }

        // Only a bounded number of checks look for a stream the sound server does not know.
        Assert.False(detector.NeedsSources);
        Assert.Null(Frames(detector, Sources(s_mic, s_monitor, s_mic)));
    }

    [Fact]
    public void SwitchingToAnotherSourceWhileTheOldOneExists_IsNotALoss()
    {
        var detector = Recording();
        var moved = Sources(s_otherMic, s_monitor, s_mic, s_otherMic);
        Assert.Null(Frames(detector, moved));
        Assert.True(detector.NeedsSources);
        Assert.Null(Frames(detector, moved));
        Assert.False(detector.NeedsSources);

        // The abandoned microphone no longer matters; the new one does.
        Assert.Null(Frames(detector, Sources(s_otherMic, s_monitor, s_otherMic)));
        Assert.Null(Frames(detector, Sources(s_monitor, s_monitor)));
        Assert.NotNull(Frames(detector, Sources(s_monitor, s_monitor)));
    }

    [Fact]
    public void StreamMovedJustBeforeItsSourceIsRemoved_IsALoss()
    {
        var detector = Recording();
        Assert.Null(Frames(detector, Sources(s_monitor, s_monitor, s_mic)));
        Assert.Null(Frames(detector, Sources(s_monitor, s_monitor)));
        Assert.NotNull(Frames(detector, Sources(s_monitor, s_monitor)));
    }

    [Fact]
    public void SourceRecreatedWithinOneCheck_IsNotALoss()
    {
        var detector = Recording();
        Assert.Null(Frames(detector, Sources(null, s_monitor)));
        var recreated = s_mic with { Index = "72" };
        Assert.Null(Frames(detector, Sources(recreated, s_monitor, recreated)));
        Assert.False(detector.NeedsSources);
    }

    [Fact]
    public void ResumedWhileTheMicrophoneIsStillAway_IsReportedAgain()
    {
        var loss = new MicrophoneLoss("usb-mic", "Monitor of Speakers");
        var onMonitor = new MicrophoneLossDetector(loss);
        Frames(onMonitor, Sources(s_monitor, s_monitor));
        Assert.Equal(loss, Frames(onMonitor, Sources(s_monitor, s_monitor)));

        _samples = 0;
        var withoutFrames = new MicrophoneLossDetector(loss);
        for (var check = 0; check < 9; check++)
        {
            Assert.Null(NoFrames(withoutFrames, Sources(null, s_monitor)));
        }

        Assert.Equal(new MicrophoneLoss("usb-mic", null), NoFrames(withoutFrames, Sources(null, s_monitor)));

        var onOtherMic = new MicrophoneLossDetector(loss);
        Frames(onOtherMic, Sources(s_otherMic, s_monitor, s_otherMic));
        Assert.Null(Frames(onOtherMic, Sources(s_otherMic, s_monitor, s_otherMic)));
    }

    [Fact]
    public void MissingFramesFromAnAttachedMicrophone_AreNotALoss()
    {
        var detector = Recording();
        for (var check = 0; check < 20; check++)
        {
            Assert.Null(NoFrames(detector));
            Assert.True(detector.NeedsSources);
            Assert.Null(NoFrames(detector, Sources(s_mic, s_monitor, s_mic)));
        }
    }

    [Fact]
    public void ResumedStreamThatAttachesSlowly_IsNotALoss()
    {
        var detector = new MicrophoneLossDetector(new MicrophoneLoss("usb-mic", null));
        for (var check = 0; check < 5; check++)
        {
            Assert.Null(NoFrames(detector, Sources(null, s_monitor, s_mic)));
        }

        Assert.Null(Frames(detector, Sources(s_mic, s_monitor, s_mic)));
    }

    [Fact]
    public void ResumedOnAReturnedMicrophoneThatStartsSlowly_IsNotALoss()
    {
        var detector = new MicrophoneLossDetector(new MicrophoneLoss("usb-mic", null));
        for (var check = 0; check < 5; check++)
        {
            Assert.Null(NoFrames(detector, Sources(s_mic, s_monitor, s_mic)));
        }

        Assert.Null(Frames(detector));
    }

    [Fact]
    public void Pactl_FindsOnlyThisProcessesStream()
    {
        const string outputs = """
            Source Output #59
            	Client: 58
            	Source: 51
            	Properties:
            		application.name = "PipeWire ALSA [typewhisper]"
            Source Output #60
            	Client: 61
            	Source: 33
            """;
        const string clients = """
            Client #58
            	Driver: PipeWire
            	Properties:
            		application.process.id = "4242"
            Client #61
            	Properties:
            		application.process.id = "42"
            """;
        const string sources = """
            Source #33
            	Name: speakers.monitor
            	Description: Monitor of Speakers
            	Monitor of Sink: speakers
            Source #51
            	Name: usb-mic
            	Description: Müller USB Microphone
            	Monitor of Sink: n/a
            """;

        var parsed = PactlCaptureSourceProbe.Parse(outputs, sources, clients, 4242);

        Assert.Equal(new CaptureSource("51", "usb-mic", "Müller USB Microphone", false), parsed.Current);
        Assert.Equal(s_monitor, parsed.All[0]);
        Assert.Null(PactlCaptureSourceProbe.Parse(outputs, sources, clients, 1).Current);
        Assert.Null(
            PactlCaptureSourceProbe.Parse(outputs.Replace("Source: 51", "Source: 4294967295"), sources, clients, 4242).Current
        );
    }

    [Theory]
    [InlineData("Event 'remove' on source #51", true)]
    [InlineData("Event 'new' on source #51", true)]
    [InlineData("Event 'change' on source-output #59", true)]
    [InlineData("Event 'change' on source #51", false)]
    [InlineData("Event 'new' on source-output #59", true)]
    [InlineData("Event 'remove' on source-output #59", false)]
    [InlineData(null, false)]
    public void Pactl_ReactsToSourcesAndCaptureStreams(string? line, bool relevant) =>
        Assert.Equal(relevant, PactlCaptureSourceProbe.IsRelevant(line));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Recorder_PausesKeepsTheAudioAndResumesIntoTheSameRecording(bool switched)
    {
        var probe = new FakeProbe { Current = Sources(s_mic, s_monitor, s_mic) };
        using var audio = Audio(TimeSpan.FromMilliseconds(50), probe);
        using var recorder = new RecorderService(audio, RecorderServiceTests.Settings(), _directory);
        Assert.True(await recorder.StartAsync());
        audio.ProcessAudioBufferForTest([0.1f, -0.1f, 0.2f, -0.2f]);
        await probe.Queried();

        probe.Current = Sources(switched ? s_monitor : null, s_monitor);
        probe.Changed?.Invoke();

        await WaitUntil(() => recorder.State == RecorderState.Paused, "The Recorder kept running without its microphone.");
        Assert.Equal(
            switched
                ? Loc.Instance.GetString("Recorder.StatusMicrophoneSwitched", "Monitor of Speakers")
                : Loc.Instance["Recorder.StatusMicrophoneLost"],
            recorder.MicrophoneLostMessage
        );
        await WaitUntil(() => recorder.ActiveDuration == TimeSpan.FromSeconds(4.0 / 16000), "Shown time differs from the audio.");

        probe.Current = Sources(s_mic, s_monitor, s_mic);
        await recorder.ResumeAsync();
        Assert.Null(recorder.MicrophoneLostMessage);
        audio.ProcessAudioBufferForTest([0.3f, -0.3f]);
        var result = await recorder.StopAsync();

        Assert.NotNull(result);
        Assert.Equal(6, RecorderWavSegments.SampleCount(result.Wav));
    }

    [Fact]
    public async Task RecorderPage_ShowsTheLossOnlyUntilTheRecordingEnds()
    {
        using var audio = Audio(TimeSpan.FromMilliseconds(20));
        using var recorder = new RecorderService(audio, RecorderServiceTests.Settings(), _directory);
        using var playback = new AudioPlaybackService();
        var page = new RecorderSectionViewModel(
            recorder,
            playback,
            _directory,
            (_, _) => Task.FromResult<string?>(null),
            action => action()
        );
        Assert.True(await recorder.StartAsync());
        audio.ProcessAudioBufferForTest([0.1f, -0.1f]);

        await WaitUntil(
            () => page.StatusText == Loc.Instance["Recorder.StatusMicrophoneLost"],
            "The page does not show the loss."
        );

        // Stopped through the API, so the page's own Stop does not set a status.
        Assert.NotNull(await recorder.StopAsync());
        await WaitUntil(() => page.StatusText == Loc.Instance["Recorder.StatusReady"], "The page still shows the loss.");
    }

    private static AudioRecordingService Audio(TimeSpan checkInterval, ICaptureSourceProbe? probe = null) =>
        new(_ => { }, () => 0, () => { })
        {
            SourceProbe = probe,
            MicrophoneCheckInterval = checkInterval,
        };

    private static async Task WaitUntil(Func<bool> condition, string failure)
    {
        for (var attempt = 0; attempt < 500 && !condition(); attempt++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition(), failure);
    }

    private sealed class FakeProbe : ICaptureSourceProbe
    {
        private readonly TaskCompletionSource _queried = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal CaptureSources? Current { get; set; }
        internal Action? Changed { get; private set; }

        internal Task<Task> Queried() => Task.WhenAny(_queried.Task, Task.Delay(TimeSpan.FromSeconds(5)));

        public Task<CaptureSources?> QueryAsync()
        {
            var snapshot = Current;
            _queried.TrySetResult();
            return Task.FromResult(snapshot);
        }

        public IDisposable Subscribe(Action onChanged)
        {
            Changed = onChanged;
            return new MemoryStream();
        }
    }
}
