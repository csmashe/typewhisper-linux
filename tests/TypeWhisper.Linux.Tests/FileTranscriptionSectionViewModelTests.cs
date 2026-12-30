using System.Collections.Concurrent;
using System.Diagnostics;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class FileTranscriptionSectionViewModelTests : IDisposable
{
    private readonly string _tempDir = TestPaths.CreateTempDirectory(
        "TypeWhisper.FileTranscriptionSectionViewModelTests"
    );
    private readonly List<ModelManagerService> _modelManagers = [];
    private readonly List<PluginManager> _pluginManagers = [];

    public void Dispose()
    {
        foreach (var modelManager in _modelManagers)
        {
            modelManager.Dispose();
        }

        foreach (var pluginManager in _pluginManagers)
        {
            pluginManager.Dispose();
        }

        try
        {
            TestPaths.DeleteDirectory(_tempDir);
        }
        catch
        {
            // best-effort temp cleanup
        }
    }

    [Fact]
    public void ClearQueue_RemovesTerminalItems_KeepsActiveAndQueued()
    {
        var vm = CreateViewModel();
        AddItem(vm, "done.wav", FileTranscriptionQueueItemStatus.Completed);
        AddItem(vm, "cancel.wav", FileTranscriptionQueueItemStatus.Cancelled);
        AddItem(vm, "boom.wav", FileTranscriptionQueueItemStatus.Error);
        AddItem(vm, "weird.xyz", FileTranscriptionQueueItemStatus.Unsupported);
        AddItem(vm, "waiting.wav", FileTranscriptionQueueItemStatus.Queued);
        AddItem(vm, "running.wav", FileTranscriptionQueueItemStatus.Transcribing);

        Assert.True(vm.HasClearableItems);

        vm.ClearQueueCommand.Execute(null);

        var remaining = vm.Items.Select(i => i.Status).ToList();
        Assert.Equal(
            new[]
            {
                FileTranscriptionQueueItemStatus.Queued,
                FileTranscriptionQueueItemStatus.Transcribing,
            },
            remaining);
        Assert.False(vm.HasClearableItems);
    }

    [Fact]
    public void HasClearableItems_FalseWhenNoTerminalItems()
    {
        var vm = CreateViewModel();
        AddItem(vm, "waiting.wav", FileTranscriptionQueueItemStatus.Queued);

        Assert.False(vm.HasClearableItems);
    }

    [Fact]
    public void AddFiles_KeepsPathsThatDifferOnlyByCase()
    {
        var vm = CreateViewModel();
        var upper = Path.Join(_tempDir, "Case.xyz");
        var lower = Path.Join(_tempDir, "case.xyz");

        vm.AddFilesCommand.Execute([upper, lower, upper]);

        Assert.Equal([upper, lower], vm.Items.Select(i => i.FilePath));
    }

    [Fact]
    public void Constructor_WithConfiguredAutoStart_WaitsForExplicitEntryPoint()
    {
        var watchPath = Path.Join(_tempDir, "configured-auto-start");
        Directory.CreateDirectory(watchPath);
        var settings = CreateSettingsWithWatchFolder(watchPath, autoStart: true);
        var vm = CreateViewModel(settings);

        try
        {
            Assert.False(vm.IsWatchFolderRunning);

            vm.TryAutoStartWatchFolder();

            Assert.True(vm.IsWatchFolderRunning);
            Assert.Equal(watchPath, vm.WatchFolderPath);
        }
        finally
        {
            vm.StopWatchFolderCommand.Execute(null);
        }
    }

    [Fact]
    public void Constructor_WithPoisonedAutoStartPath_DoesNotThrow()
    {
        var settings = CreateSettingsWithPoisonedWatchFolder(autoStart: true);
        FileTranscriptionSectionViewModel? vm = null;

        var exception = Record.Exception(() => vm = CreateViewModel(settings));

        Assert.Null(exception);
        Assert.NotNull(vm);
        Assert.False(vm.IsWatchFolderRunning);
    }

    [Fact]
    public async Task AutoStart_WhenPluginCapabilitiesAreEmpty_ClassifiesReadinessBeforeProcessor()
    {
        var watchPath = Path.Join(_tempDir, "not-ready-watch");
        var outputPath = Path.Join(_tempDir, "not-ready-output");
        Directory.CreateDirectory(watchPath);
        Directory.CreateDirectory(outputPath);
        File.WriteAllBytes(Path.Join(watchPath, "waiting.wav"), [1, 2, 3]);
        var settings = CreateSettingsWithWatchFolder(watchPath, autoStart: true);
        settings.Save(
            settings.Current with
            {
                WatchFolderOutputPath = outputPath,
            }
        );
        var processor = new CountingProcessor();
        var watchFolder = new WatchFolderService(
            Path.Join(_tempDir, "not-ready-data"),
            readinessRetryDelay: static (_, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            }
        );
        var completion = new TaskCompletionSource<WatchFolderHistoryItem>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        watchFolder.FileProcessed += (_, item) => completion.TrySetResult(item);
        var vm = CreateViewModel(settings, processor, watchFolder);

        try
        {
            vm.TryAutoStartWatchFolder();

            var item = await completion.Task.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.False(item.Success);
            Assert.Equal("Transcription engines are not ready.", item.ErrorMessage);
            Assert.Equal(0, processor.CallCount);
            Assert.Single(watchFolder.CurrentRun!.FailedFingerprints);
        }
        finally
        {
            await watchFolder.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await watchFolder.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("boom", true)]
    [InlineData(null, false)]
    public async Task WatchFolder_WithDeleteSource_KeepsTheRecordingWhenSpeakerLabelsAreMissing(string? labelError, bool kept)
    {
        var labelWarning = labelError is null ? null : SpeakerLabelWarning.Failed(null, labelError);
        var watchPath = Path.Join(_tempDir, "speaker-labels-watch");
        Directory.CreateDirectory(watchPath);
        var sourcePath = Path.Join(watchPath, "meeting.wav");
        File.WriteAllBytes(sourcePath, [1, 2, 3]);
        var plugin = new FakeTranscriptionPlugin("com.test.speaker-labels", "speaker-labels");
        var pluginManager = CreatePluginManager(plugin);
        await pluginManager.EnablePluginAsync(plugin.PluginId);
        var settings = CreateSettingsWithWatchFolder(watchPath, autoStart: true);
        settings.Save(
            settings.Current with
            {
                SelectedModelId = plugin.FullModelId,
                WatchFolderOutputPath = Path.Join(_tempDir, "speaker-labels-output"),
                WatchFolderDeleteSource = true,
            }
        );
        var watchFolder = new WatchFolderService(Path.Join(_tempDir, "speaker-labels-data"));
        var completion = new TaskCompletionSource<WatchFolderHistoryItem>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        watchFolder.FileProcessed += (_, item) => completion.TrySetResult(item);
        var vm = CreateViewModel(
            settings,
            new DelegateProcessor((_, _) => Task.FromResult(UnlabelledResult(labelWarning))),
            watchFolder,
            pluginManager: pluginManager
        );

        try
        {
            vm.TryAutoStartWatchFolder();

            var item = await completion.Task.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.True(item.Success);
            Assert.True(File.Exists(item.OutputPath));
            Assert.Equal(kept, item.ShowsWarning);
            Assert.Equal(labelWarning?.Text, item.ErrorMessage);
            Assert.Equal(kept, File.Exists(sourcePath));
        }
        finally
        {
            await watchFolder.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await watchFolder.DisposeAsync();
        }
    }

    [Fact]
    public async Task QueueItem_WithoutRequestedSpeakerLabels_SaysWhy()
    {
        var vm = CreateViewModel(processor: new DelegateProcessor((_, _) => Task.FromResult(UnlabelledResult(SpeakerLabelWarning.Failed(null, "boom")))));

        var item = await StartAndWaitForTerminalAsync(vm, "meeting.wav");

        Assert.Equal(FileTranscriptionQueueItemStatus.Completed, item.Status);
        Assert.EndsWith(" boom", item.StatusText);
        // A UI-language switch rebuilds the text.
        item.RefreshLocalizedText();
        Assert.EndsWith(" boom", item.StatusText);
    }

    [Fact]
    public async Task QueueItem_LanguageChange_TranslatesTheSpeakerLabelWarning()
    {
        var original = Loc.Instance.CurrentLanguage;
        try
        {
            Loc.Instance.CurrentLanguage = "en";
            SpeakerLabelWarning[] warnings =
            [
                SpeakerLabelWarning.Failed("FileTranscription.SpeakerLabelsNoTiming"),
                new("FileTranscription.SpeakerLabelsPartial"),
                SpeakerLabelWarning.Failed(null, "boom {0}"),
            ];
            var items = new List<FileTranscriptionQueueItemViewModel>();
            foreach (var warning in warnings)
            {
                var vm = CreateViewModel(processor: new DelegateProcessor((_, _) => Task.FromResult(UnlabelledResult(warning))));
                items.Add(await StartAndWaitForTerminalAsync(vm, "meeting.wav"));
            }

            Assert.EndsWith(" No speaker labels: The engine didn't provide timestamps that match the full transcript.", items[0].StatusText);

            Loc.Instance.CurrentLanguage = "de";
            items.ForEach(item => item.RefreshLocalizedText());

            Assert.EndsWith(
                " Keine Sprecherkennzeichnung: Die Engine hat keine Zeitangaben geliefert, die zum vollständigen Transkript passen.",
                items[0].StatusText
            );
            Assert.EndsWith(
                " Einige Abschnitte haben keine Sprecherkennzeichnung, weil darin mehrere Personen sprechen.",
                items[1].StatusText
            );
            // The provider's own error text has no translation.
            Assert.EndsWith(" Keine Sprecherkennzeichnung: boom {0}", items[2].StatusText);
        }
        finally
        {
            Loc.Instance.CurrentLanguage = original;
        }
    }

    private static FileTranscriptionProcessResult UnlabelledResult(SpeakerLabelWarning? labelWarning) =>
        new(new TranscriptionResult { Text = "transcribed" }, "transcribed", labelWarning);

    [Fact]
    public async Task AutoStart_WhenDefaultSelectedEngineIsUnavailableButAnotherEngineExists_RetriesWithoutCallingProcessor()
    {
        var watchPath = Path.Join(_tempDir, "selected-engine-unavailable-watch");
        var outputPath = Path.Join(_tempDir, "selected-engine-unavailable-output");
        Directory.CreateDirectory(watchPath);
        Directory.CreateDirectory(outputPath);
        File.WriteAllBytes(Path.Join(watchPath, "waiting.wav"), [1, 2, 3]);
        var selectedPlugin = new FakeTranscriptionPlugin(
            "com.test.selected-engine-unavailable",
            "selected-engine-unavailable"
        );
        var unrelatedPlugin = new FakeTranscriptionPlugin(
            "com.test.unrelated-engine",
            "unrelated-engine"
        );
        var pluginManager = CreatePluginManager(selectedPlugin, unrelatedPlugin);
        await pluginManager.EnablePluginAsync(unrelatedPlugin.PluginId);
        var settings = CreateSettingsWithWatchFolder(watchPath, autoStart: true);
        settings.Save(
            settings.Current with
            {
                SelectedModelId = selectedPlugin.FullModelId,
                WatchFolderOutputPath = outputPath,
            }
        );
        var processor = new CountingProcessor();
        var delayCount = 0;
        var watchFolder = new WatchFolderService(
            Path.Join(_tempDir, "selected-engine-unavailable-data"),
            readinessRetryDelay: (_, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                Interlocked.Increment(ref delayCount);
                return Task.CompletedTask;
            }
        );
        var completion = new TaskCompletionSource<WatchFolderHistoryItem>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        watchFolder.FileProcessed += (_, item) => completion.TrySetResult(item);
        var vm = CreateViewModel(settings, processor, watchFolder, pluginManager: pluginManager);

        try
        {
            vm.TryAutoStartWatchFolder();

            var item = await completion.Task.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.False(item.Success);
            Assert.Equal("Transcription engines are not ready.", item.ErrorMessage);
            Assert.Equal(2, delayCount);
            Assert.Equal(0, processor.CallCount);
            Assert.Single(watchFolder.CurrentRun!.FailedFingerprints);
        }
        finally
        {
            await watchFolder.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await watchFolder.DisposeAsync();
        }
    }

    [Fact]
    public async Task AutoStart_WhenDefaultSelectedEngineActivatesDuringReadinessDelay_RePollsAndProcesses()
    {
        var watchPath = Path.Join(_tempDir, "selected-engine-activates-watch");
        var outputPath = Path.Join(_tempDir, "selected-engine-activates-output");
        Directory.CreateDirectory(watchPath);
        Directory.CreateDirectory(outputPath);
        File.WriteAllBytes(Path.Join(watchPath, "waiting.wav"), [1, 2, 3]);
        var selectedPlugin = new FakeTranscriptionPlugin(
            "com.test.selected-engine-owner",
            "custom-selected-engine"
        );
        var unrelatedPlugin = new FakeTranscriptionPlugin(
            "com.test.unrelated-active-engine",
            "unrelated-active-engine"
        );
        var pluginManager = CreatePluginManager(selectedPlugin, unrelatedPlugin);
        await pluginManager.EnablePluginAsync(unrelatedPlugin.PluginId);
        var settings = CreateSettingsWithWatchFolder(watchPath, autoStart: true);
        settings.Save(
            settings.Current with
            {
                SelectedModelId = selectedPlugin.FullModelId,
                WatchFolderOutputPath = outputPath,
            }
        );
        var processor = new SuccessfulCountingProcessor();
        var delayCount = 0;
        var watchFolder = new WatchFolderService(
            Path.Join(_tempDir, "selected-engine-activates-data"),
            readinessRetryDelay: async (_, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                if (Interlocked.Increment(ref delayCount) == 1)
                {
                    await pluginManager.EnablePluginAsync(selectedPlugin.PluginId);
                }
            }
        );
        var completion = new TaskCompletionSource<WatchFolderHistoryItem>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        watchFolder.FileProcessed += (_, item) => completion.TrySetResult(item);
        var vm = CreateViewModel(settings, processor, watchFolder, pluginManager: pluginManager);

        try
        {
            vm.TryAutoStartWatchFolder();

            var item = await completion.Task.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.True(item.Success, item.ErrorMessage);
            Assert.Equal(1, delayCount);
            Assert.Equal(1, processor.CallCount);
            Assert.Contains(selectedPlugin, pluginManager.TranscriptionEngines);
            Assert.Empty(watchFolder.CurrentRun!.FailedFingerprints);
        }
        finally
        {
            await watchFolder.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await watchFolder.DisposeAsync();
        }
    }

    [Fact]
    public void WatchLanguagesOfferRegionalVariantsOnANewProfile()
    {
        var settings = CreateSettingsWithWatchFolder(Path.Join(_tempDir, "watch"), autoStart: false);
        var vm = CreateViewModel(settings);
        Assert.Equal("auto", vm.SelectedWatchLanguage?.Code);
        foreach (var code in new[] { "pt-BR", "de-CH", "en-US" })
        {
            vm.SelectedWatchLanguage = vm.WatchLanguages.Single(option => option.Code == code);
            Assert.Equal(code, settings.Current.WatchFolderLanguage);
        }
    }

    [Fact]
    public void WatchChoicesRespectSavedRegionalLanguageAndPersistTheSelectedValues()
    {
        var settings = CreateSettingsWithWatchFolder(Path.Join(_tempDir, "watch"), autoStart: false);
        settings.Save(settings.Current with { WatchFolderOutputFormat = "SRT", WatchFolderLanguage = "pt-BR" });
        var vm = CreateViewModel(settings);

        Assert.Equal(WatchFolderOutputFormat.Srt, vm.SelectedWatchFormat?.Format);
        Assert.Equal("pt-BR", vm.SelectedWatchLanguage?.Code);
        Assert.Equal("pt-BR", settings.Current.WatchFolderLanguage);
        Assert.Equal(["md", "txt", "srt", "vtt"], vm.WatchFormats.Select(option => WatchFolderOutputFormats.ToStoredValue(option.Format)));
        vm.SelectedWatchFormat = vm.WatchFormats.Single(option => option.Format == WatchFolderOutputFormat.PlainText);
        vm.SelectedWatchLanguage = vm.WatchLanguages.Single(option => option.Code == "auto");
        Assert.Equal("txt", settings.Current.WatchFolderOutputFormat);
        Assert.Equal("auto", settings.Current.WatchFolderLanguage);
    }

    [Theory]
    [InlineData("docx", "auto", true)]
    [InlineData("md", "german", false)]
    public void InvalidWatchSettingBlocksStartupUntilRepaired(string format, string language, bool auto)
    {
        var settings = CreateSettingsWithWatchFolder(Path.Join(_tempDir, "watch"), autoStart: auto);
        settings.Save(settings.Current with { WatchFolderOutputFormat = format, WatchFolderLanguage = language });
        var vm = CreateViewModel(settings);
        try
        {
            if (auto)
                vm.TryAutoStartWatchFolder();
            else
                vm.StartWatchFolderCommand.Execute(null);

            Assert.False(vm.IsWatchFolderRunning);
            Assert.Contains(auto ? format : language, vm.WatchFolderStatusText);
            Assert.Equal(format, settings.Current.WatchFolderOutputFormat);
            Assert.Equal(language, settings.Current.WatchFolderLanguage);

            vm.WatchFolderOutputFormat = "vtt";
            vm.WatchFolderLanguage = "de";
            vm.StartWatchFolderCommand.Execute(null);
            Assert.True(vm.IsWatchFolderRunning);
            Assert.Null(vm.WatchFolderStartError);
            Assert.Equal("vtt", settings.Current.WatchFolderOutputFormat);
            Assert.Equal("de", settings.Current.WatchFolderLanguage);
        }
        finally
        {
            vm.StopWatchFolderCommand.Execute(null);
        }
    }

    [Fact]
    public void StartWatchFolder_WithPoisonedPath_ShowsErrorAndCanRecover()
    {
        var settings = CreateSettingsWithPoisonedWatchFolder(autoStart: false);
        var vm = CreateViewModel(settings);

        var exception = Record.Exception(() => vm.StartWatchFolderCommand.Execute(null));

        Assert.Null(exception);
        Assert.False(vm.IsWatchFolderRunning);
        Assert.NotNull(vm.WatchFolderStartError);
        Assert.Equal(
            Loc.Instance.GetString(
                "FileTranscription.WatchFolderStartFailed",
                vm.WatchFolderStartError
            ),
            vm.WatchFolderStatusText
        );

        var repairedPath = Path.Join(_tempDir, "repaired-watch-folder");
        Directory.CreateDirectory(repairedPath);
        vm.SetWatchFolderPath(repairedPath);
        vm.StartWatchFolderCommand.Execute(null);

        Assert.True(vm.IsWatchFolderRunning);
        Assert.Null(vm.WatchFolderStartError);
        Assert.Equal(
            Loc.Instance["FileTranscription.WatchingForNewFiles"],
            vm.WatchFolderStatusText
        );

        vm.StopWatchFolderCommand.Execute(null);
    }

    [Fact]
    public void ClearingWatchFolderPath_WhileRunning_StopsWatcher()
    {
        var watchPath = Path.Join(_tempDir, "cleared-watch-folder");
        Directory.CreateDirectory(watchPath);
        var settings = CreateSettingsWithWatchFolder(watchPath, autoStart: false);
        var vm = CreateViewModel(settings);

        try
        {
            vm.StartWatchFolderCommand.Execute(null);
            Assert.True(vm.IsWatchFolderRunning);

            vm.SetWatchFolderPath("");

            Assert.Null(settings.Current.WatchFolderPath);
            Assert.False(vm.IsWatchFolderRunning);
            Assert.Equal(Loc.Instance["FileTranscription.Stopped"], vm.WatchFolderStatusText);
        }
        finally
        {
            vm.StopWatchFolderCommand.Execute(null);
        }
    }

    [Fact]
    public void StartWatchFolder_AppliesBothTypedPaths()
    {
        var watchPath = Path.Join(_tempDir, "typed-watch-folder");
        var outputPath = Path.Join(_tempDir, "typed-output-folder");
        var settings = CreateSettingsWithWatchFolder(_tempDir, autoStart: false);
        var vm = CreateViewModel(settings);
        vm.WatchFolderPathInput = watchPath;
        vm.WatchFolderOutputPathInput = outputPath;
        Assert.Equal(_tempDir, settings.Current.WatchFolderPath);

        try
        {
            vm.StartWatchFolderCommand.Execute(null);

            Assert.True(vm.IsWatchFolderRunning);
            Assert.Equal(watchPath, settings.Current.WatchFolderPath);
            Assert.Equal(outputPath, settings.Current.WatchFolderOutputPath);
            Assert.True(Directory.Exists(watchPath));
            Assert.True(Directory.Exists(outputPath));
        }
        finally
        {
            vm.StopWatchFolderCommand.Execute(null);
        }
    }

    [Fact]
    public void StopWatchFolder_AfterFailedStart_ClearsError()
    {
        var settings = CreateSettingsWithPoisonedWatchFolder(autoStart: false);
        var vm = CreateViewModel(settings);
        vm.StartWatchFolderCommand.Execute(null);

        Assert.NotNull(vm.WatchFolderStartError);

        vm.StopWatchFolderCommand.Execute(null);

        Assert.False(vm.IsWatchFolderRunning);
        Assert.Null(vm.WatchFolderStartError);
        Assert.Equal(Loc.Instance["FileTranscription.Stopped"], vm.WatchFolderStatusText);
    }

    [Fact]
    public async Task QueueItem_ProcessorCancellationWithLiveItemToken_IsError()
    {
        var vm = CreateViewModel(
            processor: new DelegateProcessor((_, _) =>
                throw new OperationCanceledException("provider canceled"))
        );

        var item = await StartAndWaitForTerminalAsync(vm, "provider-oce.wav");

        Assert.Equal(FileTranscriptionQueueItemStatus.Error, item.Status);
        Assert.Equal("provider canceled", item.ErrorText);
    }

    [Fact]
    public async Task QueueItem_PrivateTimeout_IsError()
    {
        var vm = CreateViewModel(
            processor: new DelegateProcessor((_, _) =>
                throw new TimeoutException("provider deadline"))
        );

        var item = await StartAndWaitForTerminalAsync(vm, "timeout.wav");

        Assert.Equal(FileTranscriptionQueueItemStatus.Error, item.Status);
        Assert.Equal("provider deadline", item.ErrorText);
    }

    [Fact]
    public async Task QueueItem_GenuineItemCancellation_IsCancelled()
    {
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var vm = CreateViewModel(
            processor: new DelegateProcessor(async (onProgress, ct) =>
            {
                onProgress(
                    new FileTranscriptionProcessProgress(
                        FileTranscriptionQueueItemStatus.Transcribing,
                        "Transcribing"
                    )
                );
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                throw new UnreachableException();
            })
        );

        vm.TranscribeFileCommand.Execute("cancel.wav");
        var item = await WaitForSingleItemAsync(vm);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        vm.CancelItemCommand.Execute(item);
        await WaitForAsync(
            () => item.Status == FileTranscriptionQueueItemStatus.Cancelled,
            TimeSpan.FromSeconds(2)
        );

        Assert.Equal(FileTranscriptionQueueItemStatus.Cancelled, item.Status);
        Assert.Empty(item.ErrorText);
    }

    [Fact]
    public async Task QueueItem_DependencyFaultRacingItemCancellation_CancellationWins()
    {
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var canceled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var vm = CreateViewModel(
            processor: new DelegateProcessor(async (onProgress, ct) =>
            {
                onProgress(
                    new FileTranscriptionProcessProgress(
                        FileTranscriptionQueueItemStatus.Transcribing,
                        "Transcribing"
                    )
                );
                // ReSharper disable once UseAwaitUsing -- detaching the callback is all this needs;
                // await using would additionally block on the in-flight cancellation callback that
                // this race test is deliberately sitting inside.
                using var registration = ct.Register(() => canceled.TrySetResult());
                entered.TrySetResult();
                await canceled.Task;
                throw new HttpRequestException("provider failed during cancellation");
            })
        );

        vm.TranscribeFileCommand.Execute("race.wav");
        var item = await WaitForSingleItemAsync(vm);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        vm.CancelItemCommand.Execute(item);
        await WaitForAsync(
            () => item.Status == FileTranscriptionQueueItemStatus.Cancelled,
            TimeSpan.FromSeconds(2)
        );

        Assert.Equal(FileTranscriptionQueueItemStatus.Cancelled, item.Status);
        Assert.Empty(item.ErrorText);
    }

    [Fact]
    public void QueueItem_SynchronousProcessorFault_IsAttemptedExactlyOnce()
    {
        // Deferred posts reproduce the real dispatcher: the queue loop must not
        // respin an item whose terminal status is still in a pending post.
        var pendingPosts = new List<Action>();
        var invocations = 0;
        var vm = CreateViewModel(
            processor: new DelegateProcessor((_, _) =>
            {
                // Escape hatch so a regression fails on the count below instead
                // of spinning the test host until it is OOM-killed.
                // ReSharper disable once InvertIf -- the throw below is the normal path; inverting
                // would duplicate it into both branches.
                if (Interlocked.Increment(ref invocations) >= 5)
                {
                    foreach (var action in pendingPosts.ToList())
                    {
                        action();
                    }
                }

                throw new TimeoutException("sync fault");
            }),
            postStatus: pendingPosts.Add
        );

        vm.TranscribeFileCommand.Execute("sync-fault.wav");

        Assert.Equal(1, invocations);
        foreach (var action in pendingPosts)
        {
            action();
        }

        var item = Assert.Single(vm.Items);
        Assert.Equal(FileTranscriptionQueueItemStatus.Error, item.Status);
        Assert.Equal("sync fault", item.ErrorText);
    }

    [Theory]
    [InlineData(Withdrawal.Cancel, false)]
    [InlineData(Withdrawal.Cancel, true)]
    [InlineData(Withdrawal.CancelAll, false)]
    [InlineData(Withdrawal.CancelAll, true)]
    [InlineData(Withdrawal.Remove, false)]
    [InlineData(Withdrawal.Remove, true)]
    [InlineData(Withdrawal.CancelThenClear, false)]
    public async Task QueueItem_WithdrawnWhileWatchFolderIsBusy_IsNeverProcessed(
        Withdrawal withdrawal,
        bool gateJustOpened
    )
    {
        var watchPath = Path.Join(_tempDir, "busy-watch");
        Directory.CreateDirectory(watchPath);
        File.WriteAllBytes(Path.Join(watchPath, "watched.wav"), [1, 2, 3]);
        var plugin = new FakeTranscriptionPlugin("com.test.busy-watch", "busy-watch");
        var pluginManager = CreatePluginManager(plugin);
        await pluginManager.EnablePluginAsync(plugin.PluginId);
        var settings = CreateSettingsWithWatchFolder(watchPath, autoStart: true);
        settings.Save(
            settings.Current with
            {
                SelectedModelId = plugin.FullModelId,
                WatchFolderOutputPath = Path.Join(_tempDir, "busy-output"),
            }
        );
        var watchFolder = new WatchFolderService(Path.Join(_tempDir, "busy-data"));
        var watchedFile = new TaskCompletionSource<WatchFolderHistoryItem>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        watchFolder.FileProcessed += (_, item) => watchedFile.TrySetResult(item);
        var processor = new GatedProcessor("watched.wav");
        var ui = new ManualUiThread();
        var vm = CreateViewModel(
            settings,
            processor,
            watchFolder,
            postStatus: action => ui.Post(_ => action(), null),
            pluginManager: pluginManager
        );

        try
        {
            vm.TryAutoStartWatchFolder();
            await processor.Entered.WaitAsync(TimeSpan.FromSeconds(15));
            ui.Run(() => vm.AddFilesCommand.Execute(["first.wav", "second.wav"]));
            var first = vm.Items[0];

            if (gateJustOpened)
            {
                processor.Release();
                // The queue now owns the gate, but its continuation has not run on the UI thread.
                await WaitForAsync(() => ui.HasPendingWork, TimeSpan.FromSeconds(15));
            }

            ui.Run(() => Withdraw(vm, first, withdrawal));
            if (withdrawal == Withdrawal.CancelThenClear)
            {
                // Clear finished only takes the row once its posted Cancelled status has landed.
                ui.Pump();
                ui.Run(() => vm.ClearQueueCommand.Execute(null));
                Assert.DoesNotContain(first, vm.Items);
            }

            processor.Release();
            await ui.PumpUntilAsync(() => !vm.IsProcessing);

            Assert.True((await watchedFile.Task.WaitAsync(TimeSpan.FromSeconds(15))).Success);
            string[] expected = withdrawal == Withdrawal.CancelAll
                ? ["watched.wav"]
                : ["watched.wav", "second.wav"];
            Assert.Equal(expected, processor.Files);
            if (withdrawal is Withdrawal.Cancel or Withdrawal.CancelAll)
            {
                Assert.Equal(FileTranscriptionQueueItemStatus.Cancelled, first.Status);
            }
            else
            {
                Assert.DoesNotContain(first, vm.Items);
            }

            ui.Run(() => vm.AddFilesCommand.Execute(["first.wav"]));
            await ui.PumpUntilAsync(() => !vm.IsProcessing);

            Assert.Equal([.. expected, "first.wav"], processor.Files);
            Assert.Equal(FileTranscriptionQueueItemStatus.Completed, vm.Items[^1].Status);
        }
        finally
        {
            processor.Release();
            await watchFolder.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await watchFolder.DisposeAsync();
        }
    }

    [Fact]
    public async Task CancelAll_WhileAFileIsTranscribing_DoesNotStartTheNextOne()
    {
        var processor = new GatedProcessor("running.wav");
        var ui = new ManualUiThread();
        var vm = CreateViewModel(
            processor: processor,
            postStatus: action => ui.Post(_ => action(), null)
        );
        ui.Run(() => vm.AddFilesCommand.Execute(["running.wav", "waiting.wav"]));
        await ui.PumpUntilAsync(() =>
            vm.Items[0].Status == FileTranscriptionQueueItemStatus.Transcribing
        );

        ui.Run(() => vm.CancelCommand.Execute(null));
        await ui.PumpUntilAsync(() => !vm.IsProcessing);

        Assert.Equal(["running.wav"], processor.Files);
        Assert.All(
            vm.Items,
            item => Assert.Equal(FileTranscriptionQueueItemStatus.Cancelled, item.Status)
        );
    }

    public enum Withdrawal
    {
        Cancel,
        CancelAll,
        Remove,
        CancelThenClear,
    }

    private static void Withdraw(
        FileTranscriptionSectionViewModel vm,
        FileTranscriptionQueueItemViewModel item,
        Withdrawal withdrawal
    )
    {
        switch (withdrawal)
        {
            case Withdrawal.Cancel:
            case Withdrawal.CancelThenClear:
                vm.CancelItemCommand.Execute(item);
                break;
            case Withdrawal.CancelAll:
                vm.CancelCommand.Execute(null);
                break;
            case Withdrawal.Remove:
                vm.RemoveItemCommand.Execute(item);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(withdrawal), withdrawal, null);
        }
    }

    private static async Task<FileTranscriptionQueueItemViewModel> StartAndWaitForTerminalAsync(
        FileTranscriptionSectionViewModel vm,
        string fileName
    )
    {
        vm.TranscribeFileCommand.Execute(fileName);
        var item = await WaitForSingleItemAsync(vm);
        await WaitForAsync(
            () => item.Status is FileTranscriptionQueueItemStatus.Error
                or FileTranscriptionQueueItemStatus.Cancelled
                or FileTranscriptionQueueItemStatus.Completed,
            TimeSpan.FromSeconds(2)
        );
        return item;
    }

    private static async Task<FileTranscriptionQueueItemViewModel> WaitForSingleItemAsync(
        FileTranscriptionSectionViewModel vm
    )
    {
        await WaitForAsync(() => vm.Items.Count == 1, TimeSpan.FromSeconds(2));
        return Assert.Single(vm.Items);
    }

    private static async Task WaitForAsync(Func<bool> condition, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition() && stopwatch.Elapsed < timeout)
        {
            await Task.Delay(10);
        }

        Assert.True(condition(), $"Condition was not met within {timeout}.");
    }

    private static void AddItem(
        FileTranscriptionSectionViewModel vm,
        string name,
        FileTranscriptionQueueItemStatus status
    ) => vm.Items.Add(new FileTranscriptionQueueItemViewModel(name, status));

    private SettingsService CreateSettingsWithPoisonedWatchFolder(bool autoStart)
    {
        var poisonedParent = Path.Join(_tempDir, $"poisoned-parent-{Guid.NewGuid():N}");
        File.WriteAllText(poisonedParent, "not a directory");

        var settings = new SettingsService(Path.Join(_tempDir, $"settings-{Guid.NewGuid():N}.json"));
        settings.Save(
            settings.Current with
            {
                WatchFolderPath = Path.Join(poisonedParent, "watch-folder"),
                WatchFolderAutoStart = autoStart,
            }
        );
        return settings;
    }

    private SettingsService CreateSettingsWithWatchFolder(string watchPath, bool autoStart)
    {
        var settings = new SettingsService(
            Path.Join(_tempDir, $"settings-{Guid.NewGuid():N}.json")
        );
        settings.Save(
            settings.Current with
            {
                WatchFolderPath = watchPath,
                WatchFolderAutoStart = autoStart,
            }
        );
        return settings;
    }

    private FileTranscriptionSectionViewModel CreateViewModel(
        SettingsService? settings = null,
        IFileTranscriptionProcessor? processor = null,
        WatchFolderService? watchFolder = null,
        Action<Action>? postStatus = null,
        PluginManager? pluginManager = null
    )
    {
        settings ??= new SettingsService(Path.Join(_tempDir, "settings.json"));
        var commands = new SystemCommandAvailabilityService();
        var audioFiles = new AudioFileService(commands);
        watchFolder ??= new WatchFolderService(
            Path.Join(_tempDir, $"watch-folder-data-{Guid.NewGuid():N}")
        );
        pluginManager ??= TestPluginManagerFactory.Create();
        if (!_pluginManagers.Contains(pluginManager))
        {
            _pluginManagers.Add(pluginManager);
        }
        var models = new ModelManagerService(pluginManager, settings);
        _modelManagers.Add(models);
        return new FileTranscriptionSectionViewModel(
            processor ?? new StubProcessor(),
            settings,
            audioFiles,
            watchFolder,
            models,
            pluginManager,
            // Synchronous post: mirrors the real Dispatcher.UIThread serialization
            // without a headless dispatcher to pump.
            postStatus ?? (action => action())
        );
    }

    private static PluginManager CreatePluginManager(params FakeTranscriptionPlugin[] plugins)
    {
        var pluginDirectory = Path.GetDirectoryName(
            typeof(FileTranscriptionSectionViewModelTests).Assembly.Location
        )!;
        return TestPluginManagerFactory.Create(
            loadedPlugins: plugins
                .Select(plugin =>
                    TestPluginManagerFactory.CreateLoadedPlugin(
                        pluginDirectory,
                        plugin.PluginId,
                        plugin,
                        categories: [PluginCategory.Transcription]
                    )
                )
                .ToList()
        );
    }

    private sealed class StubProcessor : IFileTranscriptionProcessor
    {
        public Task<FileTranscriptionProcessResult> ProcessAsync(
            string filePath,
            Action<FileTranscriptionProcessProgress> onProgress,
            FileTranscriptionProcessOptions? options,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();
    }

    private sealed class CountingProcessor : IFileTranscriptionProcessor
    {
        public int CallCount { get; private set; }

        public Task<FileTranscriptionProcessResult> ProcessAsync(
            string filePath,
            Action<FileTranscriptionProcessProgress> onProgress,
            FileTranscriptionProcessOptions? options,
            CancellationToken cancellationToken
        )
        {
            CallCount++;
            throw new InvalidOperationException("Processor should not be invoked before readiness.");
        }
    }

    private sealed class SuccessfulCountingProcessor : IFileTranscriptionProcessor
    {
        public int CallCount { get; private set; }

        public Task<FileTranscriptionProcessResult> ProcessAsync(
            string filePath,
            Action<FileTranscriptionProcessProgress> onProgress,
            FileTranscriptionProcessOptions? options,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            return Task.FromResult(
                new FileTranscriptionProcessResult(
                    new TranscriptionResult { Text = "transcribed" },
                    "transcribed"
                )
            );
        }
    }

    // Holds the named file until it is released or cancelled; every other file finishes at once.
    private sealed class GatedProcessor(string heldFile) : IFileTranscriptionProcessor
    {
        private readonly TaskCompletionSource _entered = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource _released = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly ConcurrentQueue<string> _files = new();

        public Task Entered => _entered.Task;

        public IEnumerable<string> Files => _files;

        public void Release() => _released.TrySetResult();

        public async Task<FileTranscriptionProcessResult> ProcessAsync(
            string filePath,
            Action<FileTranscriptionProcessProgress> onProgress,
            FileTranscriptionProcessOptions? options,
            CancellationToken cancellationToken
        )
        {
            var fileName = Path.GetFileName(filePath);
            _files.Enqueue(fileName);
            onProgress(
                new FileTranscriptionProcessProgress(
                    FileTranscriptionQueueItemStatus.Transcribing,
                    "Transcribing"
                )
            );
            // ReSharper disable once InvertIf -- inverting would duplicate the result below into both branches.
            if (fileName == heldFile)
            {
                _entered.TrySetResult();
                await _released.Task.WaitAsync(cancellationToken);
            }

            return new FileTranscriptionProcessResult(
                new TranscriptionResult { Text = "transcribed" },
                "transcribed"
            );
        }
    }

    // Runs posted work only when pumped, so a test can act between a post and its execution.
    private sealed class ManualUiThread : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _work = new();

        public bool HasPendingWork => !_work.IsEmpty;

        public override void Post(SendOrPostCallback d, object? state) => _work.Enqueue((d, state));

        public void Run(Action action)
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try
            {
                action();
            }
            finally
            {
                SetSynchronizationContext(previous);
            }
        }

        public void Pump() =>
            Run(() =>
            {
                while (_work.TryDequeue(out var work))
                {
                    work.Callback(work.State);
                }
            });

        public Task PumpUntilAsync(Func<bool> condition) =>
            WaitForAsync(
                () =>
                {
                    Pump();
                    return condition();
                },
                TimeSpan.FromSeconds(15)
            );
    }

    private sealed class FakeTranscriptionPlugin(string pluginId, string selectionId)
        : ITranscriptionEnginePlugin,
            ITranscriptionEngineSelectionIdentity
    {
        private const string ModelId = "test-model";

        public string FullModelId => ModelManagerService.GetPluginModelId(
            TranscriptionSelectionId,
            ModelId
        );
        public string PluginId { get; } = pluginId;
        public string PluginName => PluginId;
        public string PluginVersion => "1.0.0";
        public string ProviderId => TranscriptionSelectionId;
        public string ProviderDisplayName => PluginName;
        public bool IsConfigured => true;
        public IReadOnlyList<PluginModelInfo> TranscriptionModels { get; } =
            [new(ModelId, "Test model")];
        public string SelectedModelId => ModelId;
        public bool SupportsTranslation => false;
        public string TranscriptionSelectionId { get; } = selectionId;

        public Task ActivateAsync(IPluginHostServices host) => Task.CompletedTask;

        public Task DeactivateAsync() => Task.CompletedTask;

        public void SelectModel(string modelId) { }

        public Task<PluginTranscriptionResult> TranscribeAsync(
            byte[] wavAudio,
            string? language,
            bool translate,
            string? prompt,
            CancellationToken ct
        ) =>
            Task.FromResult(
                new PluginTranscriptionResult("", DetectedLanguage: null, DurationSeconds: 0)
            );

        public void Dispose() { }
    }

    private sealed class DelegateProcessor(
        Func<
            Action<FileTranscriptionProcessProgress>,
            CancellationToken,
            Task<FileTranscriptionProcessResult>
        > process
    ) : IFileTranscriptionProcessor
    {
        public Task<FileTranscriptionProcessResult> ProcessAsync(
            string filePath,
            Action<FileTranscriptionProcessProgress> onProgress,
            FileTranscriptionProcessOptions? options,
            CancellationToken cancellationToken
        ) => process(onProgress, cancellationToken);
    }
}
