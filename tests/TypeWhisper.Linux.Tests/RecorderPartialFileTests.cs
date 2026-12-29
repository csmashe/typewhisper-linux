using System.Diagnostics;
using System.Reflection;
using System.Runtime.Versioning;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.Linux.Tests;

[SupportedOSPlatform("linux")]
public sealed class RecorderPartialFileTests : IDisposable
{
    private const string PartialPattern = "recording-*.wav.partial";
    private static readonly TimeSpan s_testGuard = TimeSpan.FromSeconds(10);
    private readonly string _directory = TestPaths.CreateTempDirectory("TypeWhisper.RecorderPartialFileTests");

    public void Dispose() => TestPaths.DeleteDirectory(_directory);

    [Fact]
    public async Task PartialFile_IsOwnerOnlyAndLeftAloneWhileTheRecordingRuns()
    {
        using var audio = Audio();
        using var recorder = Recorder(audio);
        await recorder.StartAsync();
        audio.ProcessAudioBufferForTest([0.1f, -0.1f]);
        var partial = await WaitForPartialFileAsync();
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(partial));

        using var secondInstanceAudio = Audio();
        using var secondInstance = Recorder(secondInstanceAudio);
        Assert.Empty(secondInstance.RecoverInterrupted());

        var result = await recorder.StopAsync();
        Assert.NotNull(result);
        Assert.Equal(result.FilePath, Assert.Single(Directory.GetFiles(_directory)));
        Assert.Equal(result.Wav, await File.ReadAllBytesAsync(result.FilePath));
    }

    [Fact]
    public async Task UnwritableFolder_KeepsRecordingInMemoryAndSavesTheSameAudio()
    {
        var expected = await RecordTwoSegmentsAsync(breakPartialFile: false);
        var fromMemory = await RecordTwoSegmentsAsync(breakPartialFile: true);

        Assert.True(RecorderWavSegments.SampleCount(expected) > 3000);
        Assert.Equal(expected, fromMemory);
        Assert.Empty(Directory.GetFiles(_directory, PartialPattern));
    }

    // Two microphones with different sample rates, as after a device change while paused.
    private async Task<byte[]> RecordTwoSegmentsAsync(bool breakPartialFile)
    {
        var rates = new Queue<int>([48000, 44100]);
        AudioRecordingService? opened = null;
        using var audio = new AudioRecordingService(
            // ReSharper disable once AccessToModifiedClosure -- the stream opens after the assignment below.
            _ => typeof(AudioRecordingService)
                .GetProperty(nameof(AudioRecordingService.CaptureSampleRate), BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(opened, rates.Dequeue()),
            () => 0,
            () => { }
        );
        opened = audio;
        using var recorder = Recorder(audio);

        var movedAway = _directory + "-away";
        if (breakPartialFile)
        {
            Directory.Move(_directory, movedAway);
        }

        await recorder.StartAsync();
        audio.ProcessAudioBufferForTest(Tone(4801));
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        audio.ProcessAudioBufferForTest(Tone(1000));
        await recorder.PauseAsync();
        if (breakPartialFile)
        {
            Directory.Move(movedAway, _directory);
        }

        await recorder.ResumeAsync();
        audio.ProcessAudioBufferForTest(Tone(4411));
        var result = await recorder.StopAsync();
        Assert.NotNull(result);
        Assert.Equal(
            TimeSpan.FromSeconds((double)RecorderWavSegments.SampleCount(result.Wav) / RecorderWavSegments.SampleRate),
            result.Duration
        );
        return await File.ReadAllBytesAsync(result.FilePath);
    }

    [Fact]
    public async Task FailedSave_IsRecoveredByTheNextStartEvenAfterAnotherRecording()
    {
        using var audio = Audio();
        using var recorder = Recorder(audio);
        await recorder.StartAsync();
        audio.ProcessAudioBufferForTest([0.1f, -0.1f, 0.2f]);
        await WaitForPartialFileAsync();
        File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(() => recorder.StopAsync());
        }
        finally
        {
            File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        await recorder.StartAsync();
        audio.ProcessAudioBufferForTest([0.3f, -0.3f]);
        var next = await recorder.StopAsync();
        Assert.NotNull(next);
        Assert.Equal(2, RecorderWavSegments.SampleCount(await File.ReadAllBytesAsync(next.FilePath)));

        var recovered = Assert.Single(recorder.RecoverInterrupted());
        Assert.Equal(3, RecorderWavSegments.SampleCount(await File.ReadAllBytesAsync(recovered.FilePath)));
        Assert.Equal(
            new[] { next.FilePath, recovered.FilePath }.Order(),
            Directory.GetFiles(_directory).Order()
        );
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(20, 0)]
    [InlineData(44, 0)]
    [InlineData(45, 0)]
    [InlineData(44 + 2 * 100, 100)]
    [InlineData(44 + 2 * 100 + 1, 100)]
    [InlineData(44 + 2L * 16000 * 3600 + 10, 16000 * 3600)]
    public void Recovery_KeepsWholeSamplesUpToTheLimitAndDropsEmptyFiles(long length, int expectedSamples)
    {
        var path = Path.Join(_directory, "recording-cut-off.wav.partial");
        using (var file = File.Create(path))
        {
            file.SetLength(length);
        }

        var interruptedAt = new DateTime(2026, 5, 4, 3, 2, 1, DateTimeKind.Local);
        File.SetLastWriteTime(path, interruptedAt);
        using var audio = Audio();
        using var recorder = Recorder(audio);

        var recovered = recorder.RecoverInterrupted();

        if (expectedSamples == 0)
        {
            Assert.Empty(recovered);
            Assert.Empty(Directory.GetFiles(_directory));
            return;
        }

        var recording = Assert.Single(recovered);
        Assert.Equal(Path.Join(_directory, "recording-2026-05-04-030201.wav"), recording.FilePath);
        Assert.Equal(recording.FilePath, Assert.Single(Directory.GetFiles(_directory)));
        Assert.Equal(interruptedAt, File.GetLastWriteTime(recording.FilePath));
        Assert.Equal(expectedSamples, RecorderWavSegments.SampleCount(File.ReadAllBytes(recording.FilePath)));
    }

    [Fact]
    public async Task RecoveryDuringAnApiRecording_IsAnnouncedWhenThatEnds()
    {
        await File.WriteAllBytesAsync(Path.Join(_directory, "recording-cut-off.wav.partial"), new byte[244]);
        using var audio = Audio();
        using var recorder = Recorder(audio);
        using var playback = new AudioPlaybackService(() => { }, () => { }, _ => { });
        var sut = new RecorderSectionViewModel(
            recorder, playback, _directory, (_, _) => Task.FromResult<string?>(null), action => action()
        );
        await recorder.StartAsync();

        await sut.RecoverInterruptedAsync();
        Assert.Single(sut.Recordings);
        Assert.Equal(Loc.Instance["Recorder.StatusRecording"], sut.StatusText);

        await recorder.StopAsync();
        Assert.Equal(Loc.Instance["Recorder.StatusRecovered"], sut.StatusText);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoveryNotice_WhenATranscriptionEndsDuringAnApiRecording_IsShownAfterItStops(bool limitStop)
    {
        var clock = new ManualTimeProvider();
        using var audio = Audio();
        using var recorder = Recorder(audio, clock);
        using var playback = new AudioPlaybackService(() => { }, () => { }, _ => { });
        var transcription = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pageStop = Task.CompletedTask;
        var limitStopping = false;
        var pageStopEndedFirst = !limitStop;
        // Subscribed before the view model, so the transcription ends before it sees the limit stop.
        // ReSharper disable AccessToModifiedClosure, AccessToDisposedClosure -- the handler must see the later values, and QuiesceAsync ends the last stop before the using disposes the recorder.
        recorder.Changed += () =>
        {
            if (!limitStopping || recorder.State != RecorderState.Ready)
            {
                return;
            }

            transcription.TrySetResult("text");
            pageStopEndedFirst = pageStop.Wait(s_testGuard);
        };
        // ReSharper restore AccessToModifiedClosure, AccessToDisposedClosure
        var sut = new RecorderSectionViewModel(
            recorder, playback, _directory, (_, _) => transcription.Task, action => action()
        );
        await sut.ToggleRecordingCommand.ExecuteAsync(null);
        audio.ProcessAudioBufferForTest([0.1f, -0.1f]);
        pageStop = sut.ToggleRecordingCommand.ExecuteAsync(null);
        await WaitForStatusAsync(sut, "Recorder.StatusSavedTranscribing");
        await recorder.StartAsync();
        audio.ProcessAudioBufferForTest([0.1f, -0.1f]);
        await RecoverCutOffRecordingAsync(sut);

        if (limitStop)
        {
            limitStopping = true;
            clock.Advance(RecorderService.MaximumActiveDuration);
        }
        else
        {
            transcription.SetResult("text");
            await pageStop.WaitAsync(s_testGuard);
            Assert.Equal(Loc.Instance["Recorder.StatusDone"], sut.StatusText);
            await recorder.StopAsync();
        }

        await WaitForStatusAsync(sut, "Recorder.StatusRecovered");
        Assert.True(await sut.QuiesceAsync(s_testGuard));
        Assert.True(pageStopEndedFirst);
        Assert.Equal(Loc.Instance["Recorder.StatusRecovered"], sut.StatusText);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RecoveryBeforeALimitStopReportsItsResult_IsAnnouncedAfterIt(bool transcribe, bool afterSave)
    {
        var clock = new ManualTimeProvider();
        using var audio = Audio();
        using var recorder = Recorder(audio, clock);
        using var playback = new AudioPlaybackService(() => { }, () => { }, _ => { });
        var sut = new RecorderSectionViewModel(
            recorder, playback, _directory, (_, _) => Task.FromResult<string?>("text"), action => action()
        );
        await (transcribe ? sut.ToggleRecordingCommand.ExecuteAsync(null) : recorder.StartAsync());
        audio.ProcessAudioBufferForTest([0.1f, -0.1f]);
        var recovered = await RecoverBeforeTheStopReportsAsync(recorder, sut, afterSave);

        clock.Advance(RecorderService.MaximumActiveDuration);

        await WaitForStatusAsync(sut, "Recorder.StatusRecovered");
        Assert.True(recovered());
        Assert.Equal(2, sut.Recordings.Count);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData("text", false)]
    [InlineData("text", true)]
    public async Task RecoveryBeforeANormalStopReportsItsResult_IsAnnouncedAfterIt(string? transcript, bool afterSave)
    {
        using var audio = Audio();
        using var recorder = Recorder(audio);
        using var playback = new AudioPlaybackService(() => { }, () => { }, _ => { });
        var sut = new RecorderSectionViewModel(
            recorder, playback, _directory, (_, _) => Task.FromResult(transcript), action => action()
        );
        await sut.ToggleRecordingCommand.ExecuteAsync(null);
        audio.ProcessAudioBufferForTest([0.1f, -0.1f]);
        var recovered = await RecoverBeforeTheStopReportsAsync(recorder, sut, afterSave);

        await sut.ToggleRecordingCommand.ExecuteAsync(null);

        Assert.Equal(Loc.Instance["Recorder.StatusRecovered"], sut.StatusText);
        Assert.True(recovered());
        Assert.Equal(2, sut.Recordings.Count);
    }

    [Fact]
    public async Task RecoveryNotice_AfterAFailedNormalStop_WaitsForTheNextRecording()
    {
        using var audio = Audio();
        using var recorder = Recorder(audio);
        using var playback = new AudioPlaybackService(() => { }, () => { }, _ => { });
        var sut = new RecorderSectionViewModel(
            recorder, playback, _directory, (_, _) => Task.FromResult<string?>(null), action => action()
        );
        await sut.ToggleRecordingCommand.ExecuteAsync(null);
        await RecoverCutOffRecordingAsync(sut);
        await sut.ToggleRecordingCommand.ExecuteAsync(null);
        Assert.Equal(Loc.Instance["Recorder.StatusNoAudio"], sut.StatusText);

        await recorder.StartAsync();
        audio.ProcessAudioBufferForTest([0.1f, -0.1f]);
        await recorder.StopAsync();

        Assert.Equal(Loc.Instance["Recorder.StatusRecovered"], sut.StatusText);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RecoveryNotice_NeverHidesALostRecording(bool saveFails, bool recoveryEndsLast)
    {
        var expected = saveFails ? "Recorder.StatusSaveFailed" : "Recorder.StatusNoAudio";
        var clock = new ManualTimeProvider();
        using var audio = new AudioRecordingService(
            _ => { }, () => 0, () => { if (saveFails) { throw new IOException("stream stuck"); } }
        );
        using var recorder = Recorder(audio, clock);
        using var playback = new AudioPlaybackService(() => { }, () => { }, _ => { });
        var sut = new RecorderSectionViewModel(
            recorder, playback, _directory, (_, _) => Task.FromResult<string?>(null), action => action()
        );
        await sut.ToggleRecordingCommand.ExecuteAsync(null);
        if (!recoveryEndsLast)
        {
            await RecoverCutOffRecordingAsync(sut);
        }

        clock.Advance(RecorderService.MaximumActiveDuration);
        await WaitForStatusAsync(sut, expected);
        if (recoveryEndsLast)
        {
            await RecoverCutOffRecordingAsync(sut);
        }

        Assert.True(await sut.QuiesceAsync(s_testGuard));
        Assert.Equal(Loc.Instance[expected], sut.StatusText);
    }

    [Fact]
    public async Task RecoveryNotice_NeverHidesAFailedTranscription()
    {
        using var audio = Audio();
        using var recorder = Recorder(audio);
        using var playback = new AudioPlaybackService(() => { }, () => { }, _ => { });
        var sut = new RecorderSectionViewModel(
            recorder, playback, _directory, (_, _) => throw new InvalidOperationException("no model"), action => action()
        );
        await sut.ToggleRecordingCommand.ExecuteAsync(null);
        audio.ProcessAudioBufferForTest([0.1f, -0.1f]);
        await sut.ToggleRecordingCommand.ExecuteAsync(null);
        var error = sut.StatusText;
        Assert.Contains("no model", error, StringComparison.Ordinal);

        await RecoverCutOffRecordingAsync(sut);

        Assert.Equal(error, sut.StatusText);
    }

    [Fact]
    public async Task RecoveredRecording_IsListedByAge()
    {
        string[] newestFirst =
        [
            Path.Join(_directory, "recording-2026-05-05-030201.wav"),
            Path.Join(_directory, "recording-2026-05-04-030201.wav"),
            Path.Join(_directory, "recording-2026-05-03-030201.wav"),
        ];
        await File.WriteAllBytesAsync(newestFirst[0], new byte[244]);
        await File.WriteAllBytesAsync(newestFirst[2], new byte[244]);
        using var audio = Audio();
        using var recorder = Recorder(audio);
        using var playback = new AudioPlaybackService(() => { }, () => { }, _ => { });
        var sut = new RecorderSectionViewModel(
            recorder, playback, _directory, (_, _) => Task.FromResult<string?>(null), action => action()
        );

        await RecoverCutOffRecordingAsync(sut);

        Assert.Equal(newestFirst, sut.Recordings.Select(item => item.FilePath));
    }

    [Fact]
    public void Recovery_WhenTheFolderCannotBeSynced_StillReturnsThePublishedRecording()
    {
        var path = CreateCutOffRecording();
        RecoveredRecording? recovered;
        using (new UnsyncableFolder(_directory))
        {
            recovered = RecorderPartialFile.TryRecover(_directory, path);
        }

        Assert.NotNull(recovered);
        Assert.Equal(recovered.FilePath, Assert.Single(Directory.GetFiles(_directory)));
        Assert.EndsWith(".wav", recovered.FilePath, StringComparison.Ordinal);
        Assert.Equal(TimeSpan.FromSeconds(100.0 / RecorderWavSegments.SampleRate), recovered.Duration);
    }

    [Fact]
    public async Task PartialFile_WhenTheFolderCannotBeSynced_KeepsGrowing()
    {
        const int segments = 22;
        using var audio = Audio();
        using var recorder = Recorder(audio);
        await using var output = new StringWriter();
        using var listener = new TextWriterTraceListener(TextWriter.Synchronized(output));
        Trace.Listeners.Add(listener);
        try
        {
            using (new UnsyncableFolder(_directory))
            {
                await recorder.StartAsync();
                for (var segment = 1; segment <= segments; segment++)
                {
                    // Pausing writes at once, so this passes two disk flushes without waiting for them.
                    audio.ProcessAudioBufferForTest([0.1f, -0.1f]);
                    await recorder.PauseAsync();
                    if (segment < segments)
                    {
                        await recorder.ResumeAsync();
                    }
                }
            }
        }
        finally
        {
            Trace.Listeners.Remove(listener);
        }

        // Tried again at the second disk flush.
        Assert.Equal(3, output.ToString().Split("Could not sync the folder of a partial recording").Length);
        var partial = Assert.Single(Directory.GetFiles(_directory, PartialPattern));
        Assert.Equal(RecorderWavSegments.HeaderSize + segments * 2 * 2, new FileInfo(partial).Length);
    }

    [Fact]
    public async Task Close_RefusesANewRecording()
    {
        using var audio = Audio();
        using var recorder = Recorder(audio);
        await recorder.CloseAsync();

        await Assert.ThrowsAsync<RecorderBusyException>(async () => await recorder.StartAsync());
        Assert.False(audio.IsCaptureReserved);
    }

    private static AudioRecordingService Audio() => new(_ => { }, () => 0, () => { });

    private RecorderService Recorder(AudioRecordingService audio, TimeProvider? clock = null) =>
        new(audio, RecorderServiceTests.Settings(), _directory, clock);

    private string CreateCutOffRecording()
    {
        var path = Path.Join(_directory, "recording-cut-off.wav.partial");
        File.WriteAllBytes(path, new byte[RecorderWavSegments.HeaderSize + 2 * 100]);
        File.SetLastWriteTime(path, new DateTime(2026, 5, 4, 3, 2, 1, DateTimeKind.Local));
        return path;
    }

    private async Task RecoverCutOffRecordingAsync(RecorderSectionViewModel viewModel)
    {
        CreateCutOffRecording();
        await viewModel.RecoverInterruptedAsync();
    }

    private async Task<Func<bool>> RecoverBeforeTheStopReportsAsync(
        RecorderService recorder,
        RecorderSectionViewModel viewModel,
        bool afterSave
    )
    {
        if (!afterSave)
        {
            await RecoverCutOffRecordingAsync(viewModel);
            return () => true;
        }

        var recovered = false;
        // The recorder is ready again here, but the stop has not set its status yet.
        recorder.Changed += () =>
        {
            if (recorder.State == RecorderState.Ready)
            {
                recovered = Task.Run(() => RecoverCutOffRecordingAsync(viewModel)).Wait(s_testGuard);
            }
        };
        return () => recovered;
    }

    private static async Task WaitForStatusAsync(RecorderSectionViewModel viewModel, string key)
    {
        var deadline = DateTime.UtcNow + s_testGuard;
        while (viewModel.StatusText != Loc.Instance[key] && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.Equal(Loc.Instance[key], viewModel.StatusText);
    }

    private static float[] Tone(int samples) =>
        [.. Enumerable.Range(0, samples).Select(i => 0.4f * MathF.Sin(i * 0.05f) + 0.1f * MathF.Sin(i * 0.31f))];

    private async Task<string> WaitForPartialFileAsync()
    {
        var deadline = DateTime.UtcNow + s_testGuard;
        while (DateTime.UtcNow < deadline)
        {
            if (Directory.GetFiles(_directory, PartialPattern) is [var path] && new FileInfo(path).Length > 44)
            {
                return path;
            }

            await Task.Delay(20);
        }

        throw new TimeoutException("The recording was not written to disk.");
    }

    // Without read permission, files can still be created and renamed, but opening the folder to sync it fails.
    private sealed class UnsyncableFolder : IDisposable
    {
        private readonly string _path;

        public UnsyncableFolder(string path)
        {
            _path = path;
            File.SetUnixFileMode(path, UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        public void Dispose() =>
            File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
