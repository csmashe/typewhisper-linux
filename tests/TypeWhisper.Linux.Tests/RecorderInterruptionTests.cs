using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.Linux.Tests;

/// <summary>Quitting or crashing in the middle of a recording must not lose it.</summary>
public sealed class RecorderInterruptionTests : IDisposable
{
    private static readonly TimeSpan s_testGuard = TimeSpan.FromSeconds(10);
    private readonly string _directory = TestPaths.CreateTempDirectory("TypeWhisper.RecorderInterruptionTests");
    private readonly string _killedDirectory = TestPaths.CreateTempDirectory("TypeWhisper.RecorderInterruptionTests");
    private readonly AudioRecordingService _audio = new(_ => { }, () => 0, () => { });
    private readonly RecorderService _recorder;
    private int _transcriptions;

    public RecorderInterruptionTests()
    {
        _recorder = new RecorderService(_audio, RecorderServiceTests.Settings(), _directory);
    }

    public void Dispose()
    {
        _recorder.Dispose();
        _audio.Dispose();
        TestPaths.DeleteDirectory(_directory);
        TestPaths.DeleteDirectory(_killedDirectory);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Quit_SavesTheRecordingWithoutTranscribing(bool paused, bool startedByApi)
    {
        var sut = CreateViewModel(_recorder, _directory);
        await (startedByApi ? _recorder.StartAsync() : sut.ToggleRecordingCommand.ExecuteAsync(null));
        _audio.ProcessAudioBufferForTest([0.1f, -0.1f, 0.2f]);
        if (paused)
        {
            await _recorder.PauseAsync();
        }

        Assert.True(await sut.QuiesceAsync(s_testGuard));

        var saved = Assert.Single(Directory.GetFiles(_directory));
        Assert.EndsWith(".wav", saved, StringComparison.Ordinal);
        Assert.Equal(Pcm(0.1f, -0.1f, 0.2f), await ReadPcmAsync(saved));
        Assert.Equal(0, _transcriptions);
    }

    [Fact]
    public async Task Crash_IsRecoveredOnceByTheNextStart()
    {
        await _recorder.StartAsync();
        _audio.ProcessAudioBufferForTest([0.1f, -0.1f]);
        await _recorder.PauseAsync();
        await _recorder.ResumeAsync();
        _audio.ProcessAudioBufferForTest([0.2f, -0.2f, 0.3f]);
        await CopyWhatAKilledProcessLeavesAsync(expectedSamples: 5);

        var restarted = await RestartAsync();

        var recovered = Assert.Single(restarted.Recordings);
        Assert.Equal(recovered.FilePath, Assert.Single(Directory.GetFiles(_killedDirectory)));
        Assert.EndsWith(".wav", recovered.FilePath, StringComparison.Ordinal);
        Assert.Equal(Pcm(0.1f, -0.1f, 0.2f, -0.2f, 0.3f), await ReadPcmAsync(recovered.FilePath));
        Assert.Equal(Loc.Instance["Recorder.StatusRecovered"], restarted.StatusText);

        var again = await RestartAsync();
        Assert.Equal(recovered.FilePath, Assert.Single(again.Recordings).FilePath);
        Assert.Equal(Loc.Instance["Recorder.StatusReady"], again.StatusText);
    }

    private async Task<RecorderSectionViewModel> RestartAsync()
    {
        using var recorder = new RecorderService(_audio, RecorderServiceTests.Settings(), _killedDirectory);
        var viewModel = CreateViewModel(recorder, _killedDirectory);
        foreach (var stage in App.CreateBootstrapStages(new SingleServiceProvider(viewModel))
                     .Where(stage => stage.Name == "Recorder recovery"))
        {
            await stage.Action();
        }

        return viewModel;
    }

    private RecorderSectionViewModel CreateViewModel(RecorderService recorder, string directory) => new(
        recorder,
        new AudioPlaybackService(() => { }, () => { }, _ => { }),
        directory,
        (_, _) =>
        {
            _transcriptions++;
            return Task.FromResult<string?>("unexpected");
        },
        action => action()
    );

    // The writer runs in the background, so copy until its file holds all the audio.
    private async Task CopyWhatAKilledProcessLeavesAsync(int expectedSamples)
    {
        var deadline = DateTime.UtcNow + s_testGuard;
        while (DateTime.UtcNow < deadline)
        {
            if (Directory.GetFiles(_directory) is [var file])
            {
                var copy = Path.Join(_killedDirectory, Path.GetFileName(file));
                CopyLockedFile(file, copy);
                if (new FileInfo(copy).Length == RecorderWavSegments.HeaderSize + expectedSamples * 2)
                {
                    return;
                }
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("The recording was not written to disk.");
    }

    // The running recorder locks its file; another process could still read it, as cp does.
    private static void CopyLockedFile(string source, string target)
    {
        using var copy = System.Diagnostics.Process.Start("cp", [source, target]);
        copy.WaitForExit();
        Assert.Equal(0, copy.ExitCode);
    }

    private static short[] Pcm(params float[] samples) => [.. samples.Select(AudioRecordingService.ToPcm16)];

    private static async Task<short[]> ReadPcmAsync(string path)
    {
        var wav = await File.ReadAllBytesAsync(path);
        var samples = new short[RecorderWavSegments.SampleCount(wav)];
        Buffer.BlockCopy(wav, 44, samples, 0, samples.Length * 2);
        return samples;
    }

    private sealed class SingleServiceProvider(RecorderSectionViewModel viewModel) : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(RecorderSectionViewModel) ? viewModel : null;
    }
}
