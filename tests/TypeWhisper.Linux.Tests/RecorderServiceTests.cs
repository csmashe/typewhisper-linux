using Moq;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class RecorderServiceTests : IDisposable
{
    private readonly string _directory = TestPaths.CreateTempDirectory("TypeWhisper.RecorderServiceTests");

    public void Dispose() => TestPaths.DeleteDirectory(_directory);

    internal static ISettingsService Settings()
    {
        var settings = new Mock<ISettingsService>();
        settings.SetupGet(value => value.Current).Returns(AppSettings.Default);
        return settings.Object;
    }

    private static AudioRecordingService Audio() => new(_ => { }, () => 0, () => { });

    [Fact]
    public async Task PauseResume_ExcludesPausedTimeAndConcatenatesSegments()
    {
        using var audio = Audio();
        var clock = new ManualTimeProvider();
        using var recorder = new RecorderService(audio, Settings(), _directory, clock);
        Assert.True(await recorder.StartAsync());
        audio.ProcessAudioBufferForTest([0.1f, -0.1f, 0.2f, -0.2f]);
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(TimeSpan.FromSeconds(2), recorder.ActiveDuration);
        Assert.Equal(RecorderState.Recording, recorder.State);
        await recorder.PauseAsync();
        Assert.Equal(RecorderState.Paused, recorder.State);
        Assert.True(audio.IsCaptureReserved);
        Assert.Equal(TimeSpan.FromSeconds(4.0 / 16000), recorder.ActiveDuration);
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(TimeSpan.FromSeconds(4.0 / 16000), recorder.ActiveDuration);
        await recorder.ResumeAsync();
        audio.ProcessAudioBufferForTest([0.3f, -0.3f, 0.4f, -0.4f]);
        var result = await recorder.StopAsync();
        Assert.NotNull(result);
        Assert.True(File.Exists(result.FilePath));
        Assert.Equal(_directory, Path.GetDirectoryName(result.FilePath));
        Assert.Equal(8, RecorderWavSegments.SampleCount(result.Wav));
        Assert.Equal(TimeSpan.FromSeconds(8.0 / 16000), result.Duration);
        Assert.Equal(RecorderState.Ready, recorder.State);
        Assert.False(audio.IsCaptureReserved);
        Assert.True(recorder.TryGetSession(result.SessionId.ToUpperInvariant(), out var snapshot));
        Assert.Equal("completed", snapshot.Status);
        Assert.Equal(result.FilePath, snapshot.OutputFile);
    }

    [Fact]
    public async Task Start_ReportsItsSourceToStartObservers()
    {
        using var audio = Audio();
        using var recorder = new RecorderService(audio, Settings(), _directory);
        var sources = new List<RecorderStartSource>();
        recorder.RecordingStarted += _ => throw new InvalidOperationException("observer failed");
        recorder.RecordingStarted += args => sources.Add(args.Source);

        Assert.True(await recorder.StartAsync());
        Assert.Equal(RecorderState.Recording, recorder.State);
        audio.ProcessAudioBufferForTest([0.1f, -0.1f]);
        Assert.NotNull(await recorder.StopAsync());
        Assert.True(await recorder.StartAsync(RecorderStartSource.Api));

        Assert.Equal([RecorderStartSource.App, RecorderStartSource.Api], sources);
    }

    [Fact]
    public async Task Stop_MovesPreviewToDefaultChangedDuringRecording()
    {
        var table = new StaleWhileOpenDeviceTable();
        using var audio = table.CreateService();
        audio.FollowSystemDefault = true;
        Assert.True(audio.StartPreview());
        using var recorder = new RecorderService(audio, Settings(), _directory);
        Assert.True(await recorder.StartAsync());

        table.Devices.SetDefault("B|1");
        audio.CheckForDefaultDeviceChange();
        audio.ProcessAudioBufferForTest([0.1f, -0.1f]);
        Assert.NotNull(await recorder.StopAsync());

        Assert.Equal(1, table.Opened[^1]);
        Assert.Equal("B|1", audio.ActiveDeviceIdForTest);
        Assert.False(audio.MigrationPendingForTest);
    }

    [Fact]
    public async Task Stop_PublishesSavingWithFrozenDurationWhileCaptureFinalizes()
    {
        using var audio = Audio();
        var clock = new ManualTimeProvider();
        using var recorder = new RecorderService(audio, Settings(), _directory, clock);
        Assert.True(await recorder.StartAsync());
        audio.ProcessAudioBufferForTest([0.1f, -0.1f]);
        clock.Advance(TimeSpan.FromSeconds(2));

        // StopAsync is now parked in the capture drain/materialization.
        var stop = recorder.StopAsync();
        clock.Advance(TimeSpan.FromMinutes(1));

        Assert.False(stop.IsCompleted);
        Assert.Equal(RecorderState.Saving, recorder.State);
        Assert.False(recorder.IsSessionActive);
        Assert.Equal(TimeSpan.FromSeconds(2), recorder.ActiveDuration);
        Assert.True(recorder.TryGetSession(recorder.ActiveSessionId!, out var snapshot));
        Assert.Equal("finalizing", snapshot.Status);
        Assert.Equal(2, snapshot.DurationSeconds);

        var result = await stop;
        Assert.NotNull(result);
        Assert.Equal(TimeSpan.FromSeconds(2.0 / 16000), result.Duration);
    }

    [Fact]
    public async Task Pause_PublishesPausedWithFrozenDurationWhileCaptureFinalizes()
    {
        using var audio = Audio();
        var clock = new ManualTimeProvider();
        using var recorder = new RecorderService(audio, Settings(), _directory, clock);
        Assert.True(await recorder.StartAsync());
        clock.Advance(TimeSpan.FromSeconds(3));

        var pause = recorder.PauseAsync();
        clock.Advance(TimeSpan.FromMinutes(1));

        Assert.False(pause.IsCompleted);
        Assert.Equal(RecorderState.Paused, recorder.State);
        Assert.Equal(TimeSpan.FromSeconds(3), recorder.ActiveDuration);

        await pause;
        Assert.Equal(TimeSpan.Zero, recorder.ActiveDuration);
    }

    [Fact]
    public async Task StopFromPaused_WritesCombinedFile()
    {
        using var audio = Audio();
        using var recorder = new RecorderService(audio, Settings(), _directory);
        await recorder.StartAsync();
        audio.ProcessAudioBufferForTest([0.1f, -0.1f]);
        await recorder.PauseAsync();
        var result = await recorder.StopAsync();
        Assert.NotNull(result);
        Assert.Equal(2, RecorderWavSegments.SampleCount(await File.ReadAllBytesAsync(result.FilePath)));
    }

    [Fact]
    public async Task StopWithoutAudio_ReturnsNullAndReleasesReservation()
    {
        using var audio = Audio();
        using var recorder = new RecorderService(audio, Settings(), _directory);
        await recorder.StartAsync();
        Assert.Null(await recorder.StopAsync());
        Assert.False(audio.IsCaptureReserved);
        Assert.Equal(RecorderState.Ready, recorder.State);
        Assert.True(recorder.TryGetSession(recorder.ActiveSessionId!, out var snapshot));
        Assert.Equal("failed", snapshot.Status);
        Assert.Equal("No audio captured", snapshot.Error);
        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task ResumeFailure_KeepsPausedStateAndReservation()
    {
        var opens = 0;
        using var audio = new AudioRecordingService(
            _ => { if (++opens == 2) { throw new IOException("device unavailable"); } },
            () => 0,
            () => { }
        );
        using var recorder = new RecorderService(audio, Settings(), _directory);
        await recorder.StartAsync();
        audio.ProcessAudioBufferForTest([0.1f]);
        await recorder.PauseAsync();
        await Assert.ThrowsAsync<IOException>(recorder.ResumeAsync);
        Assert.Equal(RecorderState.Paused, recorder.State);
        Assert.True(audio.IsCaptureReserved);
        Assert.NotNull(await recorder.StopAsync());
    }

    [Fact]
    public async Task SessionTableKeepsAtMost100Entries()
    {
        using var audio = Audio();
        using var recorder = new RecorderService(audio, Settings(), _directory);
        var ids = new List<string>();
        for (var i = 0; i < 102; i++)
        {
            await recorder.StartAsync();
            ids.Add(recorder.ActiveSessionId!);
            await recorder.StopAsync();
        }

        Assert.Equal(100, ids.Count(id => recorder.TryGetSession(id, out _)));
        Assert.False(recorder.TryGetSession(ids[0], out _));
        Assert.False(recorder.TryGetSession(ids[1], out _));
        Assert.True(recorder.TryGetSession(ids[^1], out _));
    }

    [Fact]
    public async Task SaveFailure_ReleasesReservationAndPublishesSafeError()
    {
        var blocked = Path.Join(_directory, "not-a-directory");
        await File.WriteAllTextAsync(blocked, "blocked");
        using var audio = Audio();
        using var recorder = new RecorderService(audio, Settings(), blocked);
        await recorder.StartAsync();
        audio.ProcessAudioBufferForTest([0.1f]);
        await Assert.ThrowsAnyAsync<IOException>(() => recorder.StopAsync());
        Assert.Equal(RecorderState.Unsaved, recorder.State);
        Assert.False(audio.IsCaptureReserved);
        Assert.True(recorder.TryGetSession(recorder.ActiveSessionId!, out var snapshot));
        Assert.Equal("Could not save recording", snapshot.Error);
        Assert.Equal("failed", snapshot.Status);
    }

    [Fact]
    public async Task StopFinalizationFailure_ReleasesReservationAndFailsSession()
    {
        var stops = 0;
        using var audio = new AudioRecordingService(
            _ => { },
            () => 0,
            () => { if (++stops == 1) { throw new IOException("stream stuck"); } }
        );
        using var recorder = new RecorderService(audio, Settings(), _directory);
        await recorder.StartAsync();
        audio.ProcessAudioBufferForTest([0.1f]);
        var id = recorder.ActiveSessionId!;

        await Assert.ThrowsAsync<IOException>(() => recorder.StopAsync());

        Assert.Equal(RecorderState.Ready, recorder.State);
        Assert.False(audio.IsCaptureReserved);
        Assert.True(recorder.TryGetSession(id, out var snapshot));
        Assert.Equal("failed", snapshot.Status);
        Assert.Equal("Could not save recording", snapshot.Error);

        // A stop that failed while tearing the stream down must not strand the
        // recorder in Recording, or dictation stays blocked for the whole session.
        Assert.True(await recorder.StartAsync());
        audio.ProcessAudioBufferForTest([0.2f]);
        Assert.NotNull(await recorder.StopAsync());
    }

    [Fact]
    public async Task PauseFinalizationFailure_FailsSessionAndReleasesReservation()
    {
        var stops = 0;
        using var audio = new AudioRecordingService(
            _ => { },
            () => 0,
            () => { if (++stops == 2) { throw new IOException("stream stuck"); } }
        );
        using var recorder = new RecorderService(audio, Settings(), _directory);
        await recorder.StartAsync();
        audio.ProcessAudioBufferForTest([0.1f]);
        await recorder.PauseAsync();
        await recorder.ResumeAsync();
        audio.ProcessAudioBufferForTest([0.2f]);
        var id = recorder.ActiveSessionId!;

        await Assert.ThrowsAsync<IOException>(recorder.PauseAsync);

        // The second segment is missing in memory; the first must not later be saved alone as complete.
        Assert.Equal(RecorderState.Ready, recorder.State);
        Assert.False(audio.IsCaptureReserved);
        Assert.True(recorder.TryGetSession(id, out var snapshot));
        Assert.Equal("failed", snapshot.Status);
        Assert.Equal("Could not save recording", snapshot.Error);
        await Assert.ThrowsAsync<RecorderBusyException>(recorder.ResumeAsync);
        await Assert.ThrowsAsync<RecorderBusyException>(() => recorder.StopAsync());
        Assert.Empty(Directory.GetFiles(_directory, "recording-*.wav"));
        var recovered = Assert.Single(recorder.RecoverInterrupted());
        Assert.Equal(2, RecorderWavSegments.SampleCount(await File.ReadAllBytesAsync(recovered.FilePath)));

        Assert.True(await recorder.StartAsync());
        audio.ProcessAudioBufferForTest([0.3f]);
        Assert.NotNull(await recorder.StopAsync());
    }

    [Fact]
    public async Task StartWhileAnotherTransitionIsInFlight_ThrowsRecorderBusy()
    {
        using var audio = Audio();
        using var recorder = new RecorderService(audio, Settings(), _directory);
        await recorder.StartAsync();
        audio.ProcessAudioBufferForTest([0.1f]);

        var stop = recorder.StopAsync();
        await Assert.ThrowsAsync<RecorderBusyException>(() => recorder.StartAsync());

        Assert.NotNull(await stop);
    }

    [Fact]
    public async Task StartFailure_DoesNotCreateSessionOrRetainReservation()
    {
        using var audio = new AudioRecordingService(_ => throw new IOException("busy"), () => 0, () => { });
        using var recorder = new RecorderService(audio, Settings(), _directory);
        await Assert.ThrowsAsync<IOException>(() => recorder.StartAsync());
        Assert.Equal(RecorderState.Ready, recorder.State);
        Assert.Null(recorder.ActiveSessionId);
        Assert.False(audio.IsCaptureReserved);
    }

    [Fact]
    public async Task Dispose_StopsActiveCaptureAndReleasesReservation()
    {
        using var audio = Audio();
        var recorder = new RecorderService(audio, Settings(), _directory);
        try
        {
            Assert.True(await recorder.StartAsync());
            Assert.True(audio.IsRecording);
        }
        finally
        {
            recorder.Dispose();
        }

        Assert.False(audio.IsRecording);
        Assert.False(audio.IsCaptureReserved);
        var session = audio.TryStartRecording(false);
        Assert.NotNull(session);
        await audio.StopRecordingAsync(session);
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _timestamp;
        public override long GetTimestamp() => _timestamp;
        public void Advance(TimeSpan elapsed) => _timestamp += (long)(elapsed.TotalSeconds * TimestampFrequency);
    }
}
