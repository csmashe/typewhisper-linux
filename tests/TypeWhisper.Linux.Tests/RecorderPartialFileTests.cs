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

    private RecorderService Recorder(AudioRecordingService audio) =>
        new(audio, RecorderServiceTests.Settings(), _directory);

    private static float[] Tone(int samples) =>
        [.. Enumerable.Range(0, samples).Select(i => 0.4f * MathF.Sin(i * 0.05f) + 0.1f * MathF.Sin(i * 0.31f))];

    private async Task<string> WaitForPartialFileAsync()
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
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
}
