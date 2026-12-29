using TypeWhisper.Core;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Core.Services.HistorySearch;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class RecorderSectionViewModelTests : IDisposable
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LanguageChange_NotifiesRecordButtonWithoutRecordingStateChange(bool recording)
    {
        var original = Loc.Instance.CurrentLanguage;
        try
        {
            Loc.Instance.CurrentLanguage = "en";
            using var audio = CreateAudioService();
            var sut = CreateViewModel(audio, _tempDir, (_, _) => Task.FromResult<string?>(null));
            sut.IsRecording = recording;
            var changes = new List<string?>();
            sut.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
            Loc.Instance.CurrentLanguage = "de";
            Assert.Contains(nameof(sut.RecordButtonText), changes);
            Assert.Equal(Loc.Instance[recording ? "Recorder.Stop" : "Recorder.Record"], sut.RecordButtonText);
        }
        finally { Loc.Instance.CurrentLanguage = original; }
    }

    [Fact]
    public async Task LanguageChange_ReResolvesRecordingStatusText()
    {
        var original = Loc.Instance.CurrentLanguage;
        try
        {
            Loc.Instance.CurrentLanguage = "en";
            using var audio = CreateAudioService();
            var sut = CreateViewModel(audio, _tempDir, (_, _) => Task.FromResult<string?>(null));
            await StartRecordingWithFramesAsync(sut, audio);
            Assert.Equal(Loc.Instance["Recorder.StatusRecording"], sut.StatusText);

            Loc.Instance.CurrentLanguage = "de";
            Assert.Equal(Loc.Instance["Recorder.StatusRecording"], sut.StatusText);

            await sut.PauseResumeCommand.ExecuteAsync(null);
            Loc.Instance.CurrentLanguage = "es";
            Assert.Equal(Loc.Instance["Recorder.StatusPaused"], sut.StatusText);
        }
        finally { Loc.Instance.CurrentLanguage = original; }
    }

    private static readonly TimeSpan s_testGuard = TimeSpan.FromSeconds(5);
    private readonly string _tempDir = TestPaths.CreateTempDirectory(
        "TypeWhisper.RecorderSectionViewModelTests"
    );

    public void Dispose()
    {
        try
        {
            TestPaths.DeleteDirectory(_tempDir);
        }
        catch
        {
            // Best-effort cleanup for temp test directories.
        }
    }

    [Fact]
    public async Task PauseResumeCommand_TogglesPausedStateAndButtonTexts()
    {
        using var audio = CreateAudioService();
        var sut = CreateViewModel(audio, _tempDir, (_, _) => Task.FromResult<string?>(null));
        await StartRecordingWithFramesAsync(sut, audio);
        await sut.PauseResumeCommand.ExecuteAsync(null);
        Assert.True(sut.IsRecording);
        Assert.True(sut.IsPaused);
        Assert.True(sut.IsSessionActive);
        Assert.Equal(Loc.Instance["Recorder.Resume"], sut.PauseResumeButtonText);
        Assert.Equal(Loc.Instance["Recorder.Stop"], sut.RecordButtonText);
        Assert.Equal(Loc.Instance["Recorder.StatusPaused"], sut.StatusText);
        Assert.Equal(0, sut.AudioLevel);
        await sut.PauseResumeCommand.ExecuteAsync(null);
        Assert.False(sut.IsPaused);
        Assert.Equal(Loc.Instance["Recorder.Pause"], sut.PauseResumeButtonText);
        await sut.ToggleRecordingCommand.ExecuteAsync(null);
        Assert.False(sut.IsSessionActive);
    }

    [Fact]
    public async Task PauseResumeCommand_PauseFailureEndsSessionAndReportsSaveFailure()
    {
        var stops = 0;
        using var audio = new AudioRecordingService(
            _ => { },
            () => 0,
            () => { if (++stops == 1) { throw new IOException("stream stuck"); } }
        );
        var sut = CreateViewModel(audio, _tempDir, (_, _) => Task.FromResult<string?>(null));
        await StartRecordingWithFramesAsync(sut, audio);

        await sut.PauseResumeCommand.ExecuteAsync(null);

        Assert.False(sut.IsSessionActive);
        Assert.False(sut.IsPaused);
        Assert.Equal(Loc.Instance["Recorder.Record"], sut.RecordButtonText);
        Assert.Equal(Loc.Instance["Recorder.StatusSaveFailed"], sut.StatusText);
        Assert.Equal("0:00", sut.DurationText);
    }

    [Fact]
    public void DeleteRecordingCommand_StopsPlaybackBeforeDeleting()
    {
        var path = Path.Join(_tempDir, "recording-play.wav");
        File.WriteAllBytes(path, []);
        var stopped = false;
        using var audio = CreateAudioService();
        using var recorder = new RecorderService(audio, RecorderServiceTests.Settings(), _tempDir);
        using var playback = new AudioPlaybackService(() => { }, () => { }, _ => { }, () =>
        {
            if (!stopped) { Assert.True(File.Exists(path)); }
            stopped = true;
        });
        var sut = CreatePlaybackViewModel(recorder, playback);
        sut.TogglePlaybackCommand.Execute(sut.Recordings[0]);
        sut.DeleteRecordingCommand.Execute(sut.Recordings[0]);
        Assert.True(stopped);
        Assert.False(File.Exists(path));
        Assert.Empty(sut.Recordings);
    }

    [Fact]
    public async Task ToggleRecordingCommand_StartStopsPlayback()
    {
        var stops = 0;
        using var audio = CreateAudioService();
        using var recorder = new RecorderService(audio, RecorderServiceTests.Settings(), _tempDir);
        using var playback = new AudioPlaybackService(() => { }, () => { }, _ => { }, () => stops++);
        var sut = CreatePlaybackViewModel(recorder, playback);
        playback.Play("recording-old.wav");
        await sut.ToggleRecordingCommand.ExecuteAsync(null);
        Assert.Equal(1, stops);
        await sut.PauseResumeCommand.ExecuteAsync(null);
        await sut.PauseResumeCommand.ExecuteAsync(null);
        Assert.Equal(2, stops);
        await sut.ToggleRecordingCommand.ExecuteAsync(null);
        await sut.QuiesceAsync(s_testGuard);
        Assert.Equal(3, stops);
    }

    [Fact]
    public void TogglePlaybackCommand_PlaysRelativeNameAndStopsWhenPlaying()
    {
        string? played = null;
        var stopped = false;
        using var audio = CreateAudioService();
        using var recorder = new RecorderService(audio, RecorderServiceTests.Settings(), _tempDir);
        using var playback = new AudioPlaybackService(() => { }, () => { }, name => played = name, () => stopped = true);
        var sut = CreatePlaybackViewModel(recorder, playback);
        var item = new RecordingItem("recording-play.wav", Path.Join(_tempDir, "recording-play.wav"), DateTime.Now, TimeSpan.Zero, null);
        sut.Recordings.Add(item);
        sut.TogglePlaybackCommand.Execute(item);
        Assert.Equal(Path.GetRelativePath(TypeWhisperEnvironment.AudioPath, item.FilePath), played);
        // The native delegate seam does not publish playback state.
        item.IsPlaying = true;
        Assert.Equal(Loc.Instance["Recorder.Stop"], item.PlaybackButtonText);
        sut.TogglePlaybackCommand.Execute(item);
        Assert.True(stopped);
        Assert.False(item.IsPlaying);
        Assert.Equal(Loc.Instance["Recorder.Play"], item.PlaybackButtonText);
    }

    [Fact]
    public async Task ServiceStopFromApi_InsertsRecordingWithoutTranscribing()
    {
        var transcriptions = 0;
        using var audio = CreateAudioService();
        using var recorder = new RecorderService(audio, RecorderServiceTests.Settings(), _tempDir);
        using var playback = new AudioPlaybackService(() => { }, () => { }, _ => { });
        var sut = new RecorderSectionViewModel(
            recorder, playback, _tempDir,
            (_, _) => { transcriptions++; return Task.FromResult<string?>("unexpected"); },
            action => action()
        );
        await recorder.StartAsync();
        Assert.True(sut.IsRecording);
        audio.ProcessAudioBufferForTest([0.1f, -0.1f]);
        var result = await recorder.StopAsync(new object());
        Assert.NotNull(result);
        var item = Assert.Single(sut.Recordings);
        Assert.Equal(result.FilePath, item.FilePath);
        Assert.Null(item.Transcript);
        Assert.Equal(0, transcriptions);
        Assert.False(sut.IsRecording);
        Assert.Equal(Loc.Instance["Recorder.StatusReady"], sut.StatusText);
    }

    [Fact]
    public async Task ActiveLimit_AutomaticallySavesAndTranscribes()
    {
        using var audio = CreateAudioService();
        var clock = new ManualTimeProvider();
        var settings = RecorderServiceTests.Settings();
        using var recorder = new RecorderService(audio, settings, _tempDir, clock);
        using var playback = new AudioPlaybackService(() => { }, () => { }, _ => { });
        var transcribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sut = new RecorderSectionViewModel(
            recorder, playback, _tempDir,
            (_, _) =>
            {
                transcribed.TrySetResult();
                return Task.FromResult<string?>("At the limit");
            },
            action => action()
        );
        await StartRecordingWithFramesAsync(sut, audio);
        clock.Advance(RecorderService.MaximumActiveDuration);
        await transcribed.Task.WaitAsync(s_testGuard);
        Assert.True(await sut.QuiesceAsync(s_testGuard));
        var item = Assert.Single(sut.Recordings);
        Assert.Equal("At the limit", item.Transcript);
        Assert.True(File.Exists(item.FilePath));
        Assert.Equal(RecorderState.Ready, recorder.State);
        Assert.False(audio.IsCaptureReserved);
    }

    [Fact]
    public async Task ActiveLimit_ForApiStartedSession_SavesWithoutTranscribing()
    {
        using var audio = CreateAudioService();
        var clock = new ManualTimeProvider();
        var settings = RecorderServiceTests.Settings();
        using var recorder = new RecorderService(audio, settings, _tempDir, clock);
        using var playback = new AudioPlaybackService(() => { }, () => { }, _ => { });
        var transcriptions = 0;
        var sut = new RecorderSectionViewModel(
            recorder, playback, _tempDir,
            (_, _) =>
            {
                // ReSharper disable once AccessToModifiedClosure -- the counter is only read after the workflow settles.
                Interlocked.Increment(ref transcriptions);
                return Task.FromResult<string?>("unexpected");
            },
            action => action()
        );

        Assert.True(await recorder.StartAsync());
        audio.ProcessAudioBufferForTest([0.1f, -0.1f, 0.2f, -0.2f]);
        clock.Advance(RecorderService.MaximumActiveDuration);

        var deadline = DateTime.UtcNow + s_testGuard;
        while (recorder.State != RecorderState.Ready && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.True(await sut.QuiesceAsync(s_testGuard));
        Assert.Equal(RecorderState.Ready, recorder.State);
        var item = Assert.Single(sut.Recordings);
        Assert.True(File.Exists(item.FilePath));
        Assert.Null(item.Transcript);
        Assert.False(File.Exists(Path.ChangeExtension(item.FilePath, ".txt")));
        Assert.Equal(0, Volatile.Read(ref transcriptions));
        Assert.False(audio.IsCaptureReserved);
    }

    [Fact]
    public async Task ActiveLimit_ForApiSession_StopsEvenWhileAnEarlierTranscriptionRuns()
    {
        var transcriptionStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseTranscription = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var audio = CreateAudioService();
        var clock = new ManualTimeProvider();
        var settings = RecorderServiceTests.Settings();
        using var recorder = new RecorderService(audio, settings, _tempDir, clock);
        using var playback = new AudioPlaybackService(() => { }, () => { }, _ => { });
        var sut = new RecorderSectionViewModel(
            recorder, playback, _tempDir,
            async (_, _) =>
            {
                transcriptionStarted.TrySetResult();
                await releaseTranscription.Task;
                return "first";
            },
            action => action()
        );

        await StartRecordingWithFramesAsync(sut, audio);
        var uiStop = sut.ToggleRecordingCommand.ExecuteAsync(null);
        await transcriptionStarted.Task.WaitAsync(s_testGuard);
        var uiFile = Assert.Single(sut.Recordings).FilePath;

        // The UI workflow lane stays held by the blocked transcription, so the limit
        // must still stop this API session instead of letting capture grow forever.
        Assert.True(await recorder.StartAsync());
        audio.ProcessAudioBufferForTest([0.3f, -0.3f]);
        clock.Advance(RecorderService.MaximumActiveDuration);

        var deadline = DateTime.UtcNow + s_testGuard;
        while (recorder.State != RecorderState.Ready && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.Equal(RecorderState.Ready, recorder.State);
        Assert.False(audio.IsCaptureReserved);
        releaseTranscription.TrySetResult();
        await uiStop.WaitAsync(s_testGuard);
        Assert.True(await sut.QuiesceAsync(s_testGuard));

        var apiRecording = Assert.Single(sut.Recordings, item => item.FilePath != uiFile);
        Assert.True(File.Exists(apiRecording.FilePath));
        Assert.Null(apiRecording.Transcript);
        Assert.False(File.Exists(Path.ChangeExtension(apiRecording.FilePath, ".txt")));
    }

    [Fact]
    public async Task DeleteDuringTranscription_DoesNotWriteOrphanTranscript()
    {
        var transcriptionStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseTranscription = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var audio = CreateAudioService();
        var sut = CreateViewModel(
            audio,
            _tempDir,
            async (_, _) =>
            {
                transcriptionStarted.TrySetResult();
                await releaseTranscription.Task;
                return "late transcript";
            }
        );
        await StartRecordingWithFramesAsync(sut, audio);

        var stop = sut.ToggleRecordingCommand.ExecuteAsync(null);
        await transcriptionStarted.Task.WaitAsync(s_testGuard);
        var filePath = Assert.Single(sut.Recordings).FilePath;
        sut.DeleteRecordingCommand.Execute(sut.Recordings[0]);
        releaseTranscription.TrySetResult();
        await stop.WaitAsync(s_testGuard);

        Assert.False(File.Exists(filePath));
        Assert.False(File.Exists(Path.ChangeExtension(filePath, ".txt")));
        Assert.Empty(sut.Recordings);
    }

    [Fact]
    public async Task QuiesceAsync_AwaitsInFlightPause()
    {
        using var audio = CreateAudioService();
        var sut = CreateViewModel(audio, _tempDir, (_, _) => Task.FromResult<string?>(null));
        await StartRecordingWithFramesAsync(sut, audio);
        var pause = sut.PauseResumeCommand.ExecuteAsync(null);
        Assert.True(await sut.QuiesceAsync(s_testGuard));
        Assert.True(pause.IsCompleted);
        Assert.False(sut.IsSessionActive);
        Assert.Single(sut.Recordings);
    }

    private RecorderSectionViewModel CreatePlaybackViewModel(RecorderService recorder, AudioPlaybackService playback)
    {
        return new RecorderSectionViewModel(
            recorder, playback, _tempDir,
            (_, _) => Task.FromResult<string?>(null), action => action()
        );
    }

    [Fact]
    public async Task ToggleRecordingCommand_AwaitsAndSerializesCompleteWorkflow()
    {
        const string expectedTranscript = "A complete gated transcript.";
        var transcriptionStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseTranscription = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var audio = CreateAudioService();
        var sut = CreateViewModel(
            audio,
            _tempDir,
            async (_, _) =>
            {
                transcriptionStarted.SetResult();
                await releaseTranscription.Task;
                return expectedTranscript;
            }
        );
        await StartRecordingWithFramesAsync(sut, audio);

        var stopTask = sut.ToggleRecordingCommand.ExecuteAsync(null);
        await transcriptionStarted.Task;

        try
        {
            Assert.False(stopTask.IsCompleted);
            Assert.True(sut.ToggleRecordingCommand.IsRunning);
            Assert.False(sut.ToggleRecordingCommand.CanExecute(null));
            Assert.True(sut.IsTranscribing);
            Assert.Equal(
                Loc.Instance["Recorder.StatusSavedTranscribing"],
                sut.StatusText
            );
            Assert.Single(Directory.GetFiles(_tempDir, "recording-*.wav"));
        }
        finally
        {
            releaseTranscription.TrySetResult();
            await stopTask;
        }

        Assert.False(sut.ToggleRecordingCommand.IsRunning);
        Assert.True(sut.ToggleRecordingCommand.CanExecute(null));
        Assert.False(sut.IsRecording);
        Assert.False(sut.IsTranscribing);
        Assert.Single(sut.Recordings);
        Assert.Equal(Loc.Instance["Recorder.StatusDone"], sut.StatusText);
    }

    [Fact]
    public async Task QuiesceAsync_CancelsTranscriptionAndAwaitsWorkflow()
    {
        var transcriptionStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var cancellationObserved = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseTranscription = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var audio = CreateAudioService();
        var sut = CreateViewModel(
            audio,
            _tempDir,
            async (_, cancellationToken) =>
            {
                transcriptionStarted.TrySetResult();
                await using var registration = cancellationToken.Register(
                    cancellationObserved.SetResult
                );
                await releaseTranscription.Task;
                cancellationToken.ThrowIfCancellationRequested();
                return "shutdown should sacrifice this transcript";
            }
        );
        await StartRecordingWithFramesAsync(sut, audio);

        var stopTask = sut.ToggleRecordingCommand.ExecuteAsync(null);
        await transcriptionStarted.Task.WaitAsync(s_testGuard);
        Task<bool> quiesceTask;

        try
        {
            Assert.Single(Directory.GetFiles(_tempDir, "recording-*.wav"));

            quiesceTask = sut.QuiesceAsync(s_testGuard);
            await cancellationObserved.Task.WaitAsync(s_testGuard);

            Assert.False(quiesceTask.IsCompleted);
            Assert.False(stopTask.IsCompleted);
        }
        finally
        {
            releaseTranscription.TrySetResult();
        }

        Assert.True(await quiesceTask.WaitAsync(s_testGuard));
        await stopTask.WaitAsync(s_testGuard);
        var recording = Assert.Single(sut.Recordings);
        Assert.True(File.Exists(recording.FilePath));
        Assert.False(File.Exists(Path.ChangeExtension(recording.FilePath, ".txt")));
        Assert.Null(recording.Transcript);
    }

    [Fact]
    public async Task QuiesceAsync_ClosesCommandIngress()
    {
        using var audio = CreateAudioService();
        var sut = CreateViewModel(
            audio,
            _tempDir,
            (_, _) => Task.FromResult<string?>(null)
        );

        Assert.True(await sut.QuiesceAsync(s_testGuard).WaitAsync(s_testGuard));

        await sut.ToggleRecordingCommand.ExecuteAsync(null).WaitAsync(s_testGuard);

        Assert.False(sut.IsRecording);
        Assert.Equal(Loc.Instance["Recorder.StatusReady"], sut.StatusText);
        Assert.Empty(Directory.GetFiles(_tempDir, "recording-*.wav"));
    }

    [Fact]
    public async Task QuiesceAsync_WhenTranscriberIgnoresCancellation_TimesOut()
    {
        var transcriptionStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseTranscription = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var audio = CreateAudioService();
        var sut = CreateViewModel(
            audio,
            _tempDir,
            async (_, _) =>
            {
                transcriptionStarted.TrySetResult();
                await releaseTranscription.Task;
                return null;
            }
        );
        await StartRecordingWithFramesAsync(sut, audio);

        var stopTask = sut.ToggleRecordingCommand.ExecuteAsync(null);
        await transcriptionStarted.Task.WaitAsync(s_testGuard);
        Task<bool>? quiesceTask = null;

        try
        {
            quiesceTask = sut.QuiesceAsync(TimeSpan.FromMilliseconds(25));

            Assert.False(await quiesceTask.WaitAsync(s_testGuard));
            Assert.False(stopTask.IsCompleted);
        }
        finally
        {
            releaseTranscription.TrySetResult();
            await stopTask.WaitAsync(s_testGuard);
            if (quiesceTask is not null)
            {
                await quiesceTask.WaitAsync(s_testGuard);
            }
        }
    }

    [Fact]
    public async Task TearDownAsync_CancelsAndAwaitsRecorderBeforeAudioDispose()
    {
        var transcriptionStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var cancellationObserved = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseTranscription = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var audio = CreateAudioService();
        var sut = CreateViewModel(
            audio,
            _tempDir,
            async (_, cancellationToken) =>
            {
                transcriptionStarted.TrySetResult();
                await using var registration = cancellationToken.Register(
                    cancellationObserved.SetResult
                );
                await releaseTranscription.Task;
                cancellationToken.ThrowIfCancellationRequested();
                return "shutdown should sacrifice this transcript";
            }
        );
        await StartRecordingWithFramesAsync(sut, audio);

        var stopTask = sut.ToggleRecordingCommand.ExecuteAsync(null);
        await transcriptionStarted.Task.WaitAsync(s_testGuard);
        Task? tearDownTask = null;

        try
        {
            tearDownTask = App.TearDownAsync(new TearDownServiceProvider(sut, audio));
            await cancellationObserved.Task.WaitAsync(s_testGuard);

            Assert.False(tearDownTask.IsCompleted);
            var probeSession = Assert.IsType<AudioRecordingService.AudioCaptureSession>(
                audio.TryStartRecording(whisperModeEnabled: false)
            );
            audio.ProcessAudioBufferForTest([0.25f, -0.25f]);
            // ReSharper disable once MethodHasAsyncOverload -- the synchronous probe avoids adding an unrelated tail-drain workflow while teardown is parked.
            Assert.True(audio.StopRecording(probeSession).Length > 44);
            Assert.False(tearDownTask.IsCompleted);
        }
        finally
        {
            releaseTranscription.TrySetResult();
            await stopTask.WaitAsync(s_testGuard);
            if (tearDownTask is not null)
            {
                await tearDownTask.WaitAsync(s_testGuard);
            }

            App.ResetShutdownDisposalDecisionForTests();
        }

        Assert.Null(audio.TryStartRecording(whisperModeEnabled: false));
    }

    [Fact]
    public async Task TearDownAsync_StopsTheHistoryIndexAfterTheRecorderDrains()
    {
        var transcriptionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTranscription = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var history = new HistoryService(Path.Join(_tempDir, "history.json"));
        var gone = new TranscriptionRecord { Id = "gone", Timestamp = DateTime.UtcNow, RawText = "budget", FinalText = "budget" };
        var kept = new TranscriptionRecord { Id = "kept", Timestamp = DateTime.UtcNow, RawText = "weather", FinalText = "weather" };
        history.AddRecord(gone);
        history.AddRecord(kept);
        using var index = new HistorySearchIndex(Path.Join(_tempDir, HistorySearchIndex.DirectoryName));
        index.Upsert([HistorySearchRecord.From(gone)!, HistorySearchRecord.From(kept)!]);
        var indexer = new HistorySearchIndexer(history, index, (_, _) => { }, startupDelay: TimeSpan.FromHours(1));
        indexer.Start();
        using var audio = CreateAudioService();
        var sut = CreateViewModel(
            audio,
            _tempDir,
            async (_, cancellationToken) =>
            {
                transcriptionStarted.TrySetResult();
                await using var registration = cancellationToken.Register(cancellationObserved.SetResult);
                await releaseTranscription.Task;
                cancellationToken.ThrowIfCancellationRequested();
                return "shutdown should sacrifice this transcript";
            }
        );
        await StartRecordingWithFramesAsync(sut, audio);

        var stopTask = sut.ToggleRecordingCommand.ExecuteAsync(null);
        await transcriptionStarted.Task.WaitAsync(s_testGuard);
        Task? tearDownTask = null;
        try
        {
            tearDownTask = App.TearDownAsync(new TearDownServiceProvider(sut, audio, historySearch: indexer));
            await cancellationObserved.Task.WaitAsync(s_testGuard);
            // Removed while the recorder drains, as an admitted DELETE /v1/history would.
            history.DeleteRecord(gone.Id);
        }
        finally
        {
            releaseTranscription.TrySetResult();
            await stopTask.WaitAsync(s_testGuard);
            if (tearDownTask is not null)
            {
                await tearDownTask.WaitAsync(s_testGuard);
            }

            App.ResetShutdownDisposalDecisionForTests();
        }

        Assert.Equal([kept.Id], index.ContentHashes().Keys);
    }

    [Fact]
    public async Task TearDownAsync_WhenRecorderDrainFails_RestoresAudioAndMediaButSkipsAudioDispose()
    {
        using var audio = CreateAudioService();
        var settings = new FakeSettingsService(AppSettings.Default);
        // A faulting quiesce is a failed drain, the same path as a recorder that outlives its budget.
        var sut = new RecorderSectionViewModel(
            new RecorderService(audio, settings, _tempDir),
            new AudioPlaybackService(
                () => { },
                () => { },
                _ => { },
                () => throw new InvalidOperationException("playback wedged")
            ),
            _tempDir,
            (_, _) => Task.FromResult<string?>(null),
            action => action()
        );
        var systemAudio = new ShutdownSystemAudio();

        try
        {
            await App.TearDownAsync(new TearDownServiceProvider(sut, audio, systemAudio))
                .WaitAsync(s_testGuard);

            Assert.True(App.SkipProviderDisposal);
        }
        finally
        {
            App.ResetShutdownDisposalDecisionForTests();
        }

        Assert.Equal(1, systemAudio.RestoreAudioCalls);
        Assert.Equal(1, systemAudio.ResumeMediaCalls);
        var probeSession = Assert.IsType<AudioRecordingService.AudioCaptureSession>(
            audio.TryStartRecording(whisperModeEnabled: false)
        );
        await audio.StopRecordingAsync(probeSession);
    }

    [Fact]
    public async Task MissingMicrophoneShowsStatusAndAllowsRetryAfterReconnect()
    {
        var attempts = 0;
        using var audio = new AudioRecordingService(
            _ =>
            {
                if (++attempts == 1)
                    throw new PortAudioSharp.PortAudioException(PortAudioSharp.ErrorCode.InvalidDevice, "Error opening PortAudio Stream");
            },
            () => 0,
            () => { });
        var sut = CreateViewModel(audio, _tempDir, (_, _) => Task.FromResult<string?>(null));

        await sut.ToggleRecordingCommand.ExecuteAsync(null);

        Assert.Equal(Loc.Instance["Recorder.StatusNoMicrophone"], sut.StatusText);
        Assert.False(sut.IsSessionActive);
        Assert.False(sut.IsRecording);
        await StartRecordingWithFramesAsync(sut, audio);
        await sut.ToggleRecordingCommand.ExecuteAsync(null);
        Assert.False(sut.IsRecording);
    }

    [Fact]
    public async Task ToggleRecordingCommand_WhenAudioAlreadyOwned_ShowsNoMicrophoneAndDoesNotClaimRecording()
    {
        using var audio = CreateAudioService();
        var foreignSession = Assert.IsType<AudioRecordingService.AudioCaptureSession>(
            audio.TryStartRecording(whisperModeEnabled: false)
        );
        var sut = CreateViewModel(audio, _tempDir, (_, _) => Task.FromResult<string?>(null));

        await sut.ToggleRecordingCommand.ExecuteAsync(null);

        Assert.Equal(Loc.Instance["Recorder.StatusNoMicrophone"], sut.StatusText);
        Assert.False(sut.IsRecording);
        Assert.Equal(Loc.Instance["Recorder.Record"], sut.RecordButtonText);
        Assert.True(audio.IsRecordingOwnedBy(foreignSession));

        audio.ProcessAudioBufferForTest([0.1f, -0.1f]);
        // ReSharper disable once MethodHasAsyncOverload -- synchronous teardown keeps this focused on ownership; StopRecordingAsync would add its 120ms drain for nothing.
        Assert.True(audio.StopRecording(foreignSession).Length > 44);
    }

    [Fact]
    public async Task ToggleRecordingCommand_WhenCaptureSessionBecomesStale_SavesWhatWasCapturedAndResetsState()
    {
        using var audio = CreateAudioService();
        var sut = CreateViewModel(audio, _tempDir, (_, _) => Task.FromResult<string?>(null));
        await StartRecordingWithFramesAsync(sut, audio);
        // ReSharper disable once DisposeOnUsingVariable -- disposing mid-recording is what makes the capture session stale, the behavior under test; the using re-dispose at scope end is idempotent.
        audio.Dispose();

        await sut.ToggleRecordingCommand.ExecuteAsync(null);

        Assert.False(sut.IsRecording);
        Assert.False(sut.IsTranscribing);
        Assert.Equal(0, sut.AudioLevel);
        Assert.Equal("0:00", sut.DurationText);
        Assert.Equal(Loc.Instance["Recorder.Record"], sut.RecordButtonText);
        var saved = Assert.Single(Directory.GetFiles(_tempDir));
        Assert.Equal(4, RecorderWavSegments.SampleCount(await File.ReadAllBytesAsync(saved)));
    }

    [Fact]
    public async Task ToggleRecordingCommand_DependencyFaultCancellation_ReportsFailureNotBlankTranscript()
    {
        using var audio = CreateAudioService();
        // An OCE while the caller's token is NOT requested is a dependency fault
        // (a plugin HTTP timeout surfaces as TaskCanceledException) and must show
        // the failure status, never the blank no-transcript one.
        var sut = CreateViewModel(
            audio,
            _tempDir,
            (_, _) => Task.FromException<string?>(new TaskCanceledException("request timed out"))
        );
        await StartRecordingWithFramesAsync(sut, audio);

        await sut.ToggleRecordingCommand.ExecuteAsync(null);

        var recording = Assert.Single(sut.Recordings);
        Assert.True(File.Exists(recording.FilePath));
        Assert.Equal(
            Loc.Instance.GetString(
                "Recorder.StatusSavedTranscriptionFailed",
                "request timed out"
            ),
            sut.StatusText
        );
    }

    [Fact]
    public async Task ToggleRecordingCommand_WhenTranscriptionThrows_KeepsWavAndReportsActualFailure()
    {
        using var audio = CreateAudioService();
        var sut = CreateViewModel(
            audio,
            _tempDir,
            (_, _) => Task.FromException<string?>(new InvalidOperationException("model failed"))
        );
        await StartRecordingWithFramesAsync(sut, audio);

        await sut.ToggleRecordingCommand.ExecuteAsync(null);

        var recording = Assert.Single(sut.Recordings);
        Assert.True(File.Exists(recording.FilePath));
        Assert.False(File.Exists(Path.ChangeExtension(recording.FilePath, ".txt")));
        Assert.Null(recording.Transcript);
        Assert.Equal(
            Loc.Instance.GetString(
                "Recorder.StatusSavedTranscriptionFailed",
                "model failed"
            ),
            sut.StatusText
        );
        Assert.Contains("model failed", sut.StatusText, StringComparison.Ordinal);
        Assert.False(sut.IsRecording);
        Assert.False(sut.IsTranscribing);
    }

    [Fact]
    public async Task ToggleRecordingCommand_ForwardsConfiguredLanguageToTranscriptionEngine()
    {
        var plugin = new LanguageRecordingPlugin();
        var settings = new FakeSettingsService(
            AppSettings.Default with
            {
                Language = "de", SelectedModelId = plugin.FullModelId,
            }
        );
        using var pluginManager = TestPluginManagerFactory.Create();
        PluginManagerTestAccess.SetTranscriptionEngines(pluginManager, [plugin]);
        using var models = new ModelManagerService(
            pluginManager,
            settings,
            new SystemCommandAvailabilityService()
        );
        using var audio = CreateAudioService();
        var sut = new RecorderSectionViewModel(
            new RecorderService(audio, settings, _tempDir),
            new AudioPlaybackService(() => { }, () => { }, _ => { }),
            models, settings, _tempDir
        );
        await StartRecordingWithFramesAsync(sut, audio);

        await sut.ToggleRecordingCommand.ExecuteAsync(null);

        Assert.Equal(["de"], plugin.ReceivedLanguages);
        Assert.Equal(Loc.Instance["Recorder.StatusDone"], sut.StatusText);
    }

    [Fact]
    public async Task ToggleRecordingCommand_WhenWavCommitFails_ShowsSaveFailureAndRecovers()
    {
        var poisonedParent = Path.Join(_tempDir, "poisoned-parent");
        await File.WriteAllTextAsync(poisonedParent, "not a directory");
        var poisonedRecordingDirectory = Path.Join(poisonedParent, "recordings");
        var transcriptionInvocations = 0;
        using var audio = CreateAudioService();
        var sut = CreateViewModel(
            audio,
            poisonedRecordingDirectory,
            (_, _) =>
            {
                transcriptionInvocations++;
                return Task.FromResult<string?>("must not be returned");
            }
        );
        await StartRecordingWithFramesAsync(sut, audio);

        var exception = await Record.ExceptionAsync(
            () => sut.ToggleRecordingCommand.ExecuteAsync(null)
        );

        Assert.Null(exception);
        Assert.Equal(Loc.Instance["Recorder.StatusSaveFailed"], sut.StatusText);
        Assert.Empty(sut.Recordings);
        Assert.False(sut.HasRecordings);
        Assert.Equal(0, transcriptionInvocations);
        Assert.False(sut.IsRecording);
        Assert.False(sut.IsTranscribing);
        Assert.Equal(0, sut.AudioLevel);
        Assert.Equal("0:00", sut.DurationText);
        Assert.Equal(Loc.Instance["Recorder.Record"], sut.RecordButtonText);
        Assert.False(sut.ToggleRecordingCommand.IsRunning);
        Assert.True(sut.ToggleRecordingCommand.CanExecute(null));
    }

    [Fact]
    public async Task ToggleRecordingCommand_WhenTranscriptCommitFails_KeepsWavAndTranscript()
    {
        const string expectedTranscript = "Keep this transcript available for copying.";
        using var audio = CreateAudioService();
        var sut = CreateViewModel(
            audio,
            _tempDir,
            (_, _) =>
            {
                var wavPath = Directory.GetFiles(_tempDir, "recording-*.wav").Single();
                Directory.CreateDirectory(Path.ChangeExtension(wavPath, ".txt"));
                return Task.FromResult<string?>(expectedTranscript);
            }
        );
        await StartRecordingWithFramesAsync(sut, audio);

        await sut.ToggleRecordingCommand.ExecuteAsync(null);

        var recording = Assert.Single(sut.Recordings);
        var transcriptPath = Path.ChangeExtension(recording.FilePath, ".txt");
        Assert.True(File.Exists(recording.FilePath));
        Assert.Equal(expectedTranscript, recording.Transcript);
        Assert.False(File.Exists(transcriptPath));
        Assert.True(Directory.Exists(transcriptPath));
        Assert.Equal(
            Loc.Instance["Recorder.StatusTranscriptSaveFailed"],
            sut.StatusText
        );
        Assert.NotEqual(Loc.Instance["Recorder.StatusDone"], sut.StatusText);
        Assert.False(sut.IsRecording);
        Assert.False(sut.IsTranscribing);
        Assert.Equal("0:00", sut.DurationText);
        Assert.False(sut.ToggleRecordingCommand.IsRunning);
        Assert.True(sut.ToggleRecordingCommand.CanExecute(null));
    }

    [Fact]
    public async Task ToggleRecordingCommand_WhenTranscriptPathIsClaimedAfterWavCommit_PreservesForeignFile()
    {
        const string expectedTranscript = "Keep this transcript in the recording list.";
        byte[] foreignBytes = [0, 1, 2, 255, 3, 4];
        using var audio = CreateAudioService();
        var sut = CreateViewModel(
            audio,
            _tempDir,
            (_, _) =>
            {
                var wavPath = Directory.GetFiles(_tempDir, "recording-*.wav").Single();
                File.WriteAllBytes(Path.ChangeExtension(wavPath, ".txt"), foreignBytes);
                return Task.FromResult<string?>(expectedTranscript);
            }
        );
        await StartRecordingWithFramesAsync(sut, audio);

        await sut.ToggleRecordingCommand.ExecuteAsync(null);

        var recording = Assert.Single(sut.Recordings);
        var transcriptPath = Path.ChangeExtension(recording.FilePath, ".txt");
        Assert.True(File.Exists(recording.FilePath));
        Assert.Equal(expectedTranscript, recording.Transcript);
        Assert.Equal(foreignBytes, await File.ReadAllBytesAsync(transcriptPath));
        Assert.Equal(
            Loc.Instance["Recorder.StatusTranscriptSaveFailed"],
            sut.StatusText
        );
        Assert.False(sut.IsRecording);
        Assert.False(sut.IsTranscribing);
        Assert.Equal("0:00", sut.DurationText);
        Assert.False(sut.ToggleRecordingCommand.IsRunning);
        Assert.True(sut.ToggleRecordingCommand.CanExecute(null));
    }

    [Fact]
    public async Task ToggleRecordingCommand_DoneRequiresDurableTranscript()
    {
        const string expectedTranscript = "The full durable transcript.\nSecond line.";
        using var audio = CreateAudioService();
        var sut = CreateViewModel(
            audio,
            _tempDir,
            (_, _) => Task.FromResult<string?>(expectedTranscript)
        );
        await StartRecordingWithFramesAsync(sut, audio);

        await sut.ToggleRecordingCommand.ExecuteAsync(null);

        var recording = Assert.Single(sut.Recordings);
        var transcriptPath = Path.ChangeExtension(recording.FilePath, ".txt");
        Assert.True(File.Exists(recording.FilePath));
        Assert.Equal(expectedTranscript, recording.Transcript);
        Assert.True(File.Exists(transcriptPath));
        Assert.Equal(expectedTranscript, await File.ReadAllTextAsync(transcriptPath));
        Assert.Equal(Loc.Instance["Recorder.StatusDone"], sut.StatusText);
        Assert.False(sut.IsRecording);
        Assert.False(sut.IsTranscribing);
        Assert.Equal("0:00", sut.DurationText);
        Assert.False(sut.ToggleRecordingCommand.IsRunning);
        Assert.True(sut.ToggleRecordingCommand.CanExecute(null));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public async Task ToggleRecordingCommand_WhenTranscriptBlankOrMissing_ReportsNoTranscriptWithoutSidecar(
        string? transcript
    )
    {
        using var audio = CreateAudioService();
        var sut = CreateViewModel(audio, _tempDir, (_, _) => Task.FromResult(transcript));
        await StartRecordingWithFramesAsync(sut, audio);

        await sut.ToggleRecordingCommand.ExecuteAsync(null);

        var recording = Assert.Single(sut.Recordings);
        var transcriptPath = Path.ChangeExtension(recording.FilePath, ".txt");
        Assert.True(File.Exists(recording.FilePath));
        Assert.False(File.Exists(transcriptPath));
        Assert.Equal(Loc.Instance["Recorder.StatusSavedNoTranscript"], sut.StatusText);
        Assert.NotEqual(Loc.Instance["Recorder.StatusDone"], sut.StatusText);
        Assert.False(sut.IsTranscribing);
        Assert.Equal("0:00", sut.DurationText);
        Assert.False(sut.ToggleRecordingCommand.IsRunning);
        Assert.True(sut.ToggleRecordingCommand.CanExecute(null));
    }

    [Fact]
    public async Task AudioLevel_ServiceDeliveryIsDirectAndStoppedRecorderRejectsLaterDelivery()
    {
        var timeProvider = new ManualTimeProvider();
        var serviceJobs = new List<Action>();
        using var audio = CreateAudioService(serviceJobs.Add, timeProvider);
        var sut = CreateViewModel(audio, _tempDir, (_, _) => Task.FromResult<string?>(null));
        await sut.ToggleRecordingCommand.ExecuteAsync(null);
        Assert.True(sut.IsRecording);

        audio.ProcessAudioBufferForTest([0.1f]);
        var serviceDelivery = Assert.Single(serviceJobs);

        serviceDelivery();

        Assert.Equal(0.8, sut.AudioLevel, precision: 5);
        sut.IsRecording = false;
        sut.AudioLevel = 0;

        timeProvider.Advance(TimeSpan.FromMilliseconds(66));
        audio.ProcessAudioBufferForTest([0.2f]);
        serviceJobs[1]();

        Assert.Equal(0, sut.AudioLevel);

        sut.IsRecording = true;
        await sut.ToggleRecordingCommand.ExecuteAsync(null);
    }

    private static AudioRecordingService CreateAudioService(
        Action<Action>? postToUiThread = null,
        TimeProvider? timeProvider = null
    )
    {
        return new AudioRecordingService(
            _ => { },
            () => 0,
            () => { },
            timeProvider: timeProvider,
            postToUiThread: postToUiThread
        );
    }

    [Fact]
    public async Task QuiesceAsync_TreatsFaultedWorkflowAsDrained()
    {
        using var audio = new AudioRecordingService(
            _ => throw new InvalidOperationException("device busy"),
            () => 0,
            () => { }
        );
        var sut = CreateViewModel(audio, _tempDir, (_, _) => Task.FromResult<string?>(null));

        // A busy/unopenable microphone makes TryStartRecording rethrow, leaving the
        // published workflow faulted for the rest of the view-model's lifetime.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.ToggleRecordingCommand.ExecuteAsync(null)
        );

        // A settled-faulted workflow is a quiet recording lane: it must classify as
        // drained, not force shutdown onto the skip-all-disposal path.
        Assert.True(await sut.QuiesceAsync(TimeSpan.FromSeconds(5)));
    }

    private static RecorderSectionViewModel CreateViewModel(
        AudioRecordingService audio,
        string recordingDirectory,
        Func<byte[], CancellationToken, Task<string?>> transcribeAsync
    )
    {
        var settings = new FakeSettingsService(AppSettings.Default);
        return new RecorderSectionViewModel(
            new RecorderService(audio, settings, recordingDirectory),
            new AudioPlaybackService(() => { }, () => { }, _ => { }),
            recordingDirectory,
            transcribeAsync,
            action => action()
        );
    }

    private static async Task StartRecordingWithFramesAsync(
        RecorderSectionViewModel sut,
        AudioRecordingService audio
    )
    {
        await sut.ToggleRecordingCommand.ExecuteAsync(null);
        Assert.True(sut.IsRecording);
        Assert.Equal(Loc.Instance["Recorder.Stop"], sut.RecordButtonText);
        audio.ProcessAudioBufferForTest([0.1f, -0.1f, 0.2f, -0.2f]);
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _timestamp;

        public override long GetTimestamp()
        {
            return _timestamp;
        }

        public void Advance(TimeSpan elapsed)
        {
            _timestamp += (long)(elapsed.TotalSeconds * TimestampFrequency);
        }
    }

    private sealed class TearDownServiceProvider(
        RecorderSectionViewModel recorder,
        AudioRecordingService audio,
        ShutdownSystemAudio? systemAudio = null,
        HistorySearchIndexer? historySearch = null
    ) : IServiceProvider
    {
        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(RecorderSectionViewModel))
            {
                return recorder;
            }

            if (serviceType == typeof(HistorySearchIndexer))
            {
                return historySearch;
            }

            if (serviceType == typeof(IAudioDuckingService) || serviceType == typeof(IMediaPauseService))
            {
                return systemAudio;
            }

            return serviceType == typeof(AudioRecordingService) ? audio : null;
        }
    }

    // The shutdown restore throws so the test also proves the shutdown resume still runs after it fails.
    private sealed class ShutdownSystemAudio : IAudioDuckingService, IMediaPauseService
    {
        public int RestoreAudioCalls { get; private set; }
        public int ResumeMediaCalls { get; private set; }

        public void DuckAudio(float factor) { }

        public void RestoreAudio() =>
            throw new InvalidOperationException("Shutdown must wait for an in-flight duck.");

        public void RestoreAudioForShutdown(TimeSpan settleTimeout)
        {
            RestoreAudioCalls++;
            throw new InvalidOperationException("pactl failed");
        }

        public void PauseMedia() { }

        public void ResumeMedia() =>
            throw new InvalidOperationException("Shutdown must wait for an in-flight pause.");

        public void ResumeMediaForShutdown(TimeSpan settleTimeout) => ResumeMediaCalls++;
    }

    private sealed class FakeSettingsService(AppSettings current) : ISettingsService
    {
        // ISettingsService.Update must read and persist under the same gate as Save.
        private readonly Lock _gate = new();

        public AppSettings Current { get; private set; } = current;

        public AppSettings Load()
        {
            return Current;
        }

        public void Save(AppSettings settings)
        {
            lock (_gate)
            {
                Current = settings;
                SettingsChanged?.Invoke(settings);
            }
        }

        public AppSettings Update(Func<AppSettings, AppSettings> mutate)
        {
            lock (_gate)
            {
                var updated = mutate(Current);
                Save(updated);
                return updated;
            }
        }

        public event Action<AppSettings>? SettingsChanged;
    }

    private sealed class LanguageRecordingPlugin
        : ITranscriptionEnginePlugin,
            ITranscriptionLanguageSelectionCapabilities
    {
        private const string ModelId = "language-recorder";

        public string FullModelId => ModelManagerService.GetPluginModelId(PluginId, ModelId);
        public List<string?> ReceivedLanguages { get; } = [];
        public string PluginId => "com.test.recorder-language";
        public string PluginName => "Recorder language fake";
        public string PluginVersion => "1.0.0";
        public string ProviderId => "recorder-language";
        public string ProviderDisplayName => "Recorder language";
        public bool IsConfigured => true;
        public IReadOnlyList<PluginModelInfo> TranscriptionModels { get; } =
            [new(ModelId, "Recorder language")];
        public string? SelectedModelId { get; private set; }
        public bool SupportsTranslation => false;
        public LanguageSelectionSupport AutomaticDetectionSupport =>
            LanguageSelectionSupport.Supported;
        public LanguageSelectionSupport ExplicitSelectionSupport =>
            LanguageSelectionSupport.Supported;
        public IReadOnlyList<string> SupportedLanguages => ["de"];

        public Task ActivateAsync(IPluginHostServices host) => Task.CompletedTask;
        public Task DeactivateAsync() => Task.CompletedTask;

        public void SelectModel(string modelId)
        {
            SelectedModelId = modelId;
        }

        public Task LoadModelAsync(string modelId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            SelectedModelId = modelId;
            return Task.CompletedTask;
        }

        public Task<PluginTranscriptionResult> TranscribeAsync(
            byte[] wavAudio,
            string? language,
            bool translate,
            string? prompt,
            CancellationToken ct
        )
        {
            ct.ThrowIfCancellationRequested();
            ReceivedLanguages.Add(language);
            return Task.FromResult(
                new PluginTranscriptionResult("Aufnahme", "de", 1)
            );
        }

        public void Dispose() { }
    }
}
