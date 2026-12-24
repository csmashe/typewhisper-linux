using System.Reflection;
using System.Runtime.Versioning;
using Moq;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.Linux.Tests;

/// <summary>A recording that could not be written when it stopped is kept until it is saved or discarded.</summary>
[SupportedOSPlatform("linux")]
public sealed class RecorderFailedSaveTests : IDisposable
{
    private const UnixFileMode ReadOnly = UnixFileMode.UserRead | UnixFileMode.UserExecute;
    private const BindingFlags PrivateField = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly short[] s_recorded =
        [.. new[] { 0.1f, -0.1f, 0.2f, -0.2f, 0.3f }.Select(AudioRecordingService.ToPcm16)];
    private readonly string _directory = TestPaths.CreateTempDirectory("TypeWhisper.RecorderFailedSaveTests");
    private readonly string _elsewhere = TestPaths.CreateTempDirectory("TypeWhisper.RecorderFailedSaveTests");
    private readonly AudioRecordingService _audio = new(_ => { }, () => 0, () => { });
    private readonly Mock<IErrorLogService> _errorLog = new();
    private readonly RecorderService _recorder;
    private int _transcriptions;

    public RecorderFailedSaveTests()
    {
        _recorder = new RecorderService(_audio, RecorderServiceTests.Settings(), _directory, errorLog: _errorLog.Object);
    }

    public void Dispose()
    {
        _recorder.Dispose();
        _audio.Dispose();
        MakeWritable();
        TestPaths.DeleteDirectory(_directory);
        TestPaths.DeleteDirectory(_elsewhere);
    }

    // Where the audio is when Stop fails.
    public enum Copy
    {
        CompleteOnDisk,
        BeginningOnDisk,
        OnlyInMemory,
    }

    [Theory]
    [InlineData(Copy.CompleteOnDisk)]
    [InlineData(Copy.BeginningOnDisk)]
    [InlineData(Copy.OnlyInMemory)]
    public async Task NextRecording_StartsOnlyOnceTheFailedOneIsSaved(Copy copy)
    {
        await FailToSaveAsync(copy, () => _recorder.StopAsync());

        await Assert.ThrowsAnyAsync<RecorderBusyException>(async () => await _recorder.StartAsync());
        Assert.False(_recorder.IsSessionActive);
        Assert.False(_audio.IsCaptureReserved);
        MakeWritable();

        Assert.True(await _recorder.StartAsync());
        var first = Assert.Single(Directory.GetFiles(_directory, "*.wav"));
        Assert.Equal(s_recorded, await ReadPcmAsync(first));
        _audio.ProcessAudioBufferForTest([0.4f]);
        var second = await _recorder.StopAsync();
        Assert.NotNull(second);
        await AssertNothingToRecoverAsync(first, second.FilePath);
    }

    [Theory]
    [InlineData(Copy.CompleteOnDisk)]
    [InlineData(Copy.BeginningOnDisk)]
    [InlineData(Copy.OnlyInMemory)]
    public async Task Quit_SavesTheRecordingThatFailedBefore(Copy copy)
    {
        await FailToSaveAsync(copy, () => _recorder.StopAsync());
        MakeWritable();

        Assert.True(await CreateViewModel().QuiesceAsync(TimeSpan.FromSeconds(10)));

        var saved = Assert.Single(Directory.GetFiles(_directory, "*.wav"));
        Assert.Equal(saved, Assert.Single(Directory.GetFiles(_directory)));
        Assert.Equal(s_recorded, await ReadPcmAsync(saved));
    }

    [Theory]
    [InlineData(Copy.CompleteOnDisk)]
    [InlineData(Copy.BeginningOnDisk)]
    [InlineData(Copy.OnlyInMemory)]
    public async Task TryAgain_KeepsTheRecordingUntilItIsSavedOnceAndTranscribed(Copy copy)
    {
        var sut = CreateViewModel();
        await FailToSaveAsync(copy, () => sut.ToggleRecordingCommand.ExecuteAsync(null));
        AssertUnsaved(sut, "Recorder.SaveFailedNoPermission");

        await sut.RetrySaveCommand.ExecuteAsync(null);
        AssertUnsaved(sut, "Recorder.SaveFailedNoPermission");
        Assert.Equal(0, _transcriptions);
        MakeWritable();

        await sut.RetrySaveCommand.ExecuteAsync(null);
        Assert.False(sut.IsUnsaved);
        Assert.Null(sut.UnsavedText);
        Assert.Equal(1, _transcriptions);
        var saved = Assert.Single(sut.Recordings).FilePath;
        Assert.Equal(s_recorded, await ReadPcmAsync(saved));
        await AssertNothingToRecoverAsync(saved, Path.ChangeExtension(saved, ".txt"));
        _errorLog.Verify(
            log => log.AddEntry(
                It.Is<string>(message => message.Contains("NoPermission") && !message.Contains(_directory)),
                ErrorCategory.Recording
            ),
            Times.Exactly(2)
        );
    }

    [Theory]
    [InlineData(Copy.CompleteOnDisk)]
    [InlineData(Copy.BeginningOnDisk)]
    [InlineData(Copy.OnlyInMemory)]
    public async Task SaveAs_SavesOnceWhileTheFolderIsStillReadOnly(Copy copy)
    {
        var sut = CreateViewModel();
        await FailToSaveAsync(copy, () => sut.ToggleRecordingCommand.ExecuteAsync(null));

        await sut.SaveUnsavedAsAsync(sut.UnsavedSessionId, Path.Join(_elsewhere, "missing", "mine.wav"));
        Assert.True(sut.IsUnsaved);

        var chosen = Path.Join(_elsewhere, "mine.wav");
        await File.WriteAllTextAsync(chosen, "replaced after the user agreed");
        await sut.SaveUnsavedAsAsync(sut.UnsavedSessionId, chosen);

        Assert.False(sut.IsUnsaved);
        Assert.Equal(Loc.Instance.GetString("Recorder.StatusSavedTo", chosen), sut.StatusText);
        Assert.Equal(s_recorded, await ReadPcmAsync(chosen));
        Assert.True(_recorder.TryGetSession(_recorder.ActiveSessionId!, out var session));
        Assert.Equal("completed", session.Status);
        Assert.Equal(chosen, session.OutputFile);
        MakeWritable();
        Assert.Equal(RecorderState.Ready, _recorder.State);
        await AssertNothingToRecoverAsync();
    }

    [Fact]
    public async Task SaveAs_OverAListedRecording_DropsOnlyThatTranscript()
    {
        var listed = Path.Join(_directory, "recording-1.wav");
        var other = Path.Join(_elsewhere, "mine.wav");
        foreach (var file in new[] { listed, other })
        {
            await File.WriteAllTextAsync(file, "old audio");
            await File.WriteAllTextAsync(Path.ChangeExtension(file, ".txt"), "old text");
        }

        var sut = CreateViewModel();
        Assert.Equal("old text", Assert.Single(sut.Recordings).Transcript);
        foreach (var file in new[] { listed, other })
        {
            await FailToSaveAsync(Copy.CompleteOnDisk, () => _recorder.StopAsync());
            MakeWritable();
            await sut.SaveUnsavedAsAsync(sut.UnsavedSessionId, file);
            Assert.Equal(s_recorded, await ReadPcmAsync(file));
        }

        Assert.Null(Assert.Single(sut.Recordings).Transcript);
        Assert.False(File.Exists(Path.ChangeExtension(listed, ".txt")));
        Assert.True(File.Exists(Path.ChangeExtension(other, ".txt")));
    }

    [Fact]
    public async Task Pause_FreesTheRawAudioItNoLongerNeeds()
    {
        Assert.True(await _recorder.StartAsync());
        _audio.ProcessAudioBufferForTest([0.1f, -0.1f]);
        await _recorder.PauseAsync();

        var chunks = typeof(AudioRecordingService).GetField("_sampleChunks", PrivateField)!.GetValue(_audio);
        Assert.Empty((List<float[]>)chunks!);

        await _recorder.ResumeAsync();
        _audio.ProcessAudioBufferForTest([0.2f, -0.2f, 0.3f]);
        await _recorder.PauseAsync();
        var result = await _recorder.StopAsync();
        Assert.Equal(s_recorded, await ReadPcmAsync(result!.FilePath));
    }

    [Fact]
    public async Task Discard_RemovesTheRecordingForGood()
    {
        var sut = CreateViewModel();
        await FailToSaveAsync(Copy.CompleteOnDisk, () => sut.ToggleRecordingCommand.ExecuteAsync(null));

        await sut.DiscardUnsavedAsync(sut.UnsavedSessionId);

        Assert.False(sut.IsUnsaved);
        Assert.Equal(Loc.Instance["Recorder.StatusDiscarded"], sut.StatusText);
        MakeWritable();
        Assert.Equal(RecorderState.Ready, _recorder.State);
        await AssertNothingToRecoverAsync();
    }

    [Fact]
    public async Task Discard_KeepsTheRecordingWhenItsFileCannotBeRemovedOrEmptied()
    {
        var sut = CreateViewModel();
        await FailToSaveAsync(Copy.CompleteOnDisk, () => sut.ToggleRecordingCommand.ExecuteAsync(null));
        var partial = GetPartialFile();
        var file = typeof(RecorderPartialFile).GetField("_file", PrivateField)!;
        await using var original = (FileStream)file.GetValue(partial)!;
        // Cannot be truncated, like a file on a disk that turned read-only.
        file.SetValue(partial, new FileStream("/dev/full", FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 0));

        await sut.DiscardUnsavedAsync(sut.UnsavedSessionId);

        Assert.True(sut.IsUnsaved);
        Assert.StartsWith(
            Loc.Instance.GetString("Recorder.StatusDiscardFailed", ""), sut.StatusText, StringComparison.Ordinal
        );
        MakeWritable();
        await sut.RetrySaveCommand.ExecuteAsync(null);
        Assert.Equal(s_recorded, await ReadPcmAsync(Assert.Single(sut.Recordings).FilePath));
    }

    [Fact]
    public async Task AnswerAboutAnEarlierRecording_LeavesTheCurrentOneAlone()
    {
        var sut = CreateViewModel();
        await FailToSaveAsync(Copy.CompleteOnDisk, () => sut.ToggleRecordingCommand.ExecuteAsync(null));
        var askedAbout = sut.UnsavedSessionId;
        await SaveAndFailTheNextApiRecordingAsync();

        await sut.DiscardUnsavedAsync(askedAbout);
        var chosen = Path.Join(_elsewhere, "mine.wav");
        await sut.SaveUnsavedAsAsync(askedAbout, chosen);

        Assert.True(sut.IsUnsaved);
        Assert.False(File.Exists(chosen));
        MakeWritable();
        await sut.RetrySaveCommand.ExecuteAsync(null);
        Assert.Equal(2, Directory.GetFiles(_directory, "*.wav").Length);
    }

    [Fact]
    public async Task ApiRecordingAfterAFailedPageRecording_IsNotTranscribed()
    {
        var pendingUiWork = new Queue<Action>();
        var sut = CreateViewModel(pendingUiWork.Enqueue);
        await FailToSaveAsync(Copy.CompleteOnDisk, () => sut.ToggleRecordingCommand.ExecuteAsync(null));
        await SaveAndFailTheNextApiRecordingAsync();
        while (pendingUiWork.TryDequeue(out var work))
        {
            work();
        }

        MakeWritable();
        await sut.RetrySaveCommand.ExecuteAsync(null);

        Assert.False(sut.IsUnsaved);
        Assert.Equal(0, _transcriptions);
    }

    [Fact]
    public async Task ApiRecording_CanBeSavedFromThePageWithoutTranscribing()
    {
        var sut = CreateViewModel();
        await FailToSaveAsync(Copy.CompleteOnDisk, () => _recorder.StopAsync());
        AssertUnsaved(sut, "Recorder.SaveFailedNoPermission");
        MakeWritable();

        await sut.RetrySaveCommand.ExecuteAsync(null);

        Assert.False(sut.IsUnsaved);
        Assert.Equal(0, _transcriptions);
        await AssertNothingToRecoverAsync(Assert.Single(sut.Recordings).FilePath);
    }

    [Fact]
    public void SaveFailure_TellsAFullDiskFromAnythingElse()
    {
        using var fullDisk = new FileStream("/dev/full", FileMode.Open, FileAccess.Write, FileShare.ReadWrite, bufferSize: 0);
        var full = Assert.Throws<IOException>(() => fullDisk.Write([1]));
        Assert.Equal(RecorderSaveFailureKind.DiskFull, RecorderSaveFailure.From(full).Kind);

        var other = RecorderSaveFailure.From(new IOException("Input/output error"));
        Assert.Equal(RecorderSaveFailureKind.Other, other.Kind);
        Assert.Equal("Input/output error", other.SystemMessage);
    }

    private async Task FailToSaveAsync(Copy copy, Func<Task> stop)
    {
        if (copy == Copy.OnlyInMemory)
        {
            File.SetUnixFileMode(_directory, ReadOnly);
        }

        Assert.True(await _recorder.StartAsync());
        _audio.ProcessAudioBufferForTest([0.1f, -0.1f]);
        await _recorder.PauseAsync();
        await _recorder.ResumeAsync();
        if (copy == Copy.BeginningOnDisk)
        {
            StopPartialFileAsAFullDiskWould();
        }

        _audio.ProcessAudioBufferForTest([0.2f, -0.2f]);
        await _recorder.PauseAsync();
        await _recorder.ResumeAsync();
        _audio.ProcessAudioBufferForTest([0.3f]);
        File.SetUnixFileMode(_directory, ReadOnly);
        _ = await Record.ExceptionAsync(stop);
    }

    // An API start saves the failed recording first; its own recording then fails.
    private async Task SaveAndFailTheNextApiRecordingAsync()
    {
        MakeWritable();
        Assert.True(await _recorder.StartAsync());
        _audio.ProcessAudioBufferForTest([0.4f]);
        File.SetUnixFileMode(_directory, ReadOnly);
        await Assert.ThrowsAnyAsync<Exception>(() => _recorder.StopAsync());
    }

    private void StopPartialFileAsAFullDiskWould() =>
        typeof(RecorderPartialFile).GetField("_failed", PrivateField)!.SetValue(GetPartialFile(), true);

    private object GetPartialFile() =>
        typeof(RecorderService).GetField("_partialFile", PrivateField)!.GetValue(_recorder)!;

    private void AssertUnsaved(RecorderSectionViewModel sut, string reason)
    {
        Assert.True(sut.IsUnsaved);
        Assert.False(sut.IsRecording);
        Assert.Equal(Loc.Instance["Recorder.StatusSaveFailed"], sut.StatusText);
        Assert.Equal(Loc.Instance.GetString("Recorder.UnsavedMessage", Loc.Instance[reason]), sut.UnsavedText);
        Assert.Empty(sut.Recordings);
        Assert.Empty(Directory.GetFiles(_directory, "*.wav"));
    }

    private async Task AssertNothingToRecoverAsync(params string[] files)
    {
        _recorder.Dispose();
        using var next = new RecorderService(_audio, RecorderServiceTests.Settings(), _directory);
        Assert.Empty(await Task.Run(next.RecoverInterrupted));
        Assert.Equal(files.Order(), Directory.GetFiles(_directory).Order());
    }

    private void MakeWritable() => File.SetUnixFileMode(_directory, ReadOnly | UnixFileMode.UserWrite);

    private RecorderSectionViewModel CreateViewModel(Action<Action>? postToUiThread = null) => new(
        _recorder,
        new AudioPlaybackService(() => { }, () => { }, _ => { }),
        _directory,
        (_, _) =>
        {
            _transcriptions++;
            return Task.FromResult<string?>("text");
        },
        postToUiThread ?? (action => action())
    );

    private static async Task<short[]> ReadPcmAsync(string path)
    {
        var wav = await File.ReadAllBytesAsync(path);
        var samples = new short[RecorderWavSegments.SampleCount(wav)];
        Buffer.BlockCopy(wav, RecorderWavSegments.HeaderSize, samples, 0, samples.Length * 2);
        return samples;
    }
}
