// ReSharper disable MethodSupportsCancellation -- every WaitAsync here uses only a test-guard timeout; there is no ambient cancellation token to pass.
// ReSharper disable MethodHasAsyncOverload -- synchronous File.Read/WriteAllText is deliberate in these test assertions; the async overload would only add await noise with no benefit off the hot path.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Vocabulary;
using TypeWhisper.Tests;
using Moq;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.PluginSDK.Processes;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class WatchFolderServiceTests : IDisposable
{
    private readonly string _tempDir = CreateLocalTempDirectory();

    public void Dispose()
    {
        try
        {
            TestPaths.DeleteDirectory(_tempDir);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    // In a container the temp folder can be on a file system where writers can't be seen, and
    // files then wait 30 seconds. /dev/shm is a tmpfs, where they can.
    private static string CreateLocalTempDirectory()
    {
        var directory = TestPaths.CreateTempDirectory("TypeWhisper.WatchFolderServiceTests");
        var probe = Path.Join(directory, "probe");
        File.WriteAllBytes(probe, []);
        var state = WatchFolderSourceFile.CheckWriters(probe).State;
        File.Delete(probe);
        if (state is WatchFolderWriterState.None)
        {
            return directory;
        }

        TestPaths.DeleteDirectory(directory);
        return Directory
            .CreateDirectory(Path.Join("/dev/shm", $"TypeWhisper.Tests-{Guid.NewGuid():N}"))
            .FullName;
    }

    [Fact]
    public void Construction_WhenHistoryIsUnreadable_DegradesToEmptyWithoutClobberingIt()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            return;
        }

        var dataPath = Path.Join(_tempDir, "unreadable-history-data");
        Directory.CreateDirectory(dataPath);
        var historyPath = Path.Join(dataPath, "watch-folder-history.json");
        File.WriteAllText(historyPath, "[]");
        var originalMode = File.GetUnixFileMode(historyPath);
        try
        {
            File.SetUnixFileMode(historyPath, UnixFileMode.None);

            // History is not essential: an unreadable file must not stop the whole
            // file-transcription section from being constructed.
            using (var service = new WatchFolderService(dataPath))
            {
                Assert.Empty(service.History);
            }

            File.SetUnixFileMode(historyPath, originalMode);
            // Outside the finally, so a failed Assert.Empty stays the reported failure.
            Assert.Equal("[]", File.ReadAllText(historyPath));
        }
        finally
        {
            File.SetUnixFileMode(historyPath, originalMode);
        }
    }

    [Fact]
    public async Task FileReadiness_DeniedSourceReportsOnceThenRecoversWithTheSameFingerprint()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
            return;

        var folder = Directory.CreateDirectory(Path.Join(_tempDir, "watch")).FullName;
        var output = Path.Join(_tempDir, "output");
        var path = Path.Join(folder, "a-locked.wav");
        byte[] original = [1, 2, 3];
        File.WriteAllBytes(path, original);
        var fingerprint = CreateTestFingerprint(path);
        var mode = File.GetUnixFileMode(path);
        await using var service = new WatchFolderService(Path.Join(_tempDir, "data"))
        {
            // ReSharper disable once UsingStatementResourceInitializationExpression -- setting a constant cannot throw.
            QuietTime = TimeSpan.FromMilliseconds(100),
        };
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rescan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = new ConcurrentQueue<string>();
        service.FileProcessed += (_, item) =>
        {
            if (!item.Success)
                return;
            switch (item.FileName)
            {
                case "b-ready.wav": ready.TrySetResult(); break;
                case "c-rescan.wav": rescan.TrySetResult(); break;
                case "a-locked.wav": recovered.TrySetResult(); break;
            }
        };
        try
        {
            File.SetUnixFileMode(path, UnixFileMode.None);
            File.WriteAllBytes(Path.Join(folder, "b-ready.wav"), [4]);
            service.Start(CreateOptions(folder, output), (request, ct) =>
            {
                attempts.Enqueue(Path.GetFileName(request.FilePath));
                return TranscribeAsync(request, ct);
            });
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            File.WriteAllBytes(Path.Join(folder, "c-rescan.wav"), [5]);
            await rescan.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var error = Assert.Single(service.History, item => !item.Success);
            Assert.Equal("a-locked.wav", error.FileName);
            Assert.Equal(Loc.Instance["FileTranscription.WatchFolderPermissionDenied"], error.ErrorMessage);
            Assert.NotEqual("FileTranscription.WatchFolderPermissionDenied", error.ErrorMessage);
            Assert.Empty(error.OutputPath);
            Assert.Empty(service.CurrentRun!.FailedFingerprints);
            Assert.Equal(["b-ready.wav", "c-rescan.wav"], attempts);
            Assert.False(File.Exists(Path.Join(output, "a-locked.txt")));

            File.SetUnixFileMode(path, mode);
            await recovered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(fingerprint, CreateTestFingerprint(path));
            Assert.Equal(original, File.ReadAllBytes(path));
            Assert.Equal(["b-ready.wav", "c-rescan.wav", "a-locked.wav"], attempts);
            Assert.Single(service.History, item => !item.Success);
            Assert.Single(service.History, item => item is { Success: true, FileName: "a-locked.wav" });
        }
        finally
        {
            File.SetUnixFileMode(path, mode);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [UnsupportedOSPlatform("windows")]
    public async Task FileReadiness_DenialAfterSamplingRetriesTheUnchangedSource(bool decodeError)
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
            return;

        var folder = Directory.CreateDirectory(Path.Join(_tempDir, "watch")).FullName;
        var path = Path.Join(folder, "meeting.wav");
        File.WriteAllBytes(path, [1, 2, 3]);
        var mode = File.GetUnixFileMode(path);
        var fingerprint = CreateTestFingerprint(path);
        await using var service = new WatchFolderService(Path.Join(_tempDir, "data"));
        var denied = new TaskCompletionSource<WatchFolderHistoryItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        using var plugins = TestPluginManagerFactory.Create();
        var settings = TestPluginManagerFactory.CreateSettings(new AppSettings { SelectedModelId = "test" });
        using var models = new ModelManagerService(plugins, settings.Object);
        var runner = new FakeProcessRunner
        {
            SupervisorDefault = new ProcessRunOutcome(
                ProcessRunStatus.Exited, 1, [], "Permission denied"u8.ToArray(), ProcessOutputStatus.Complete, null),
        };
        var commands = new SystemCommandAvailabilityService(runner);
        commands.RaiseSnapshotChangedForTests(commands.GetSnapshot() with { HasFfmpeg = true });
        var processor = new FileTranscriptionProcessor(
            models,
            settings.Object,
            new AudioFileService(commands, runner),
            Mock.Of<IDictionaryService>(),
            Mock.Of<IVocabularyBoostingService>(),
            Mock.Of<IVocabularyRescoringService>(),
            Mock.Of<IPostProcessingPipeline>()
        );
        service.FileProcessed += (_, item) =>
        {
            if (item.Success)
                recovered.TrySetResult();
            else
                denied.TrySetResult(item);
        };
        try
        {
            service.Start(CreateOptions(folder, Path.Join(_tempDir, "out")), async (request, ct) =>
            {
                // Access is lost only once the last readiness check has passed.
                if (++attempts == 1)
                    File.SetUnixFileMode(path, UnixFileMode.None);

                try
                {
                    _ = await File.ReadAllBytesAsync(request.FilePath, ct);
                }
                catch (UnauthorizedAccessException) when (decodeError)
                {
                    // ffmpeg reports a decoder error for an unreadable input.
                    await processor.ProcessAsync(request.FilePath, _ => { }, null, ct);
                }
                return await TranscribeAsync(request, ct);
            });

            var failure = await denied.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(Loc.Instance["FileTranscription.WatchFolderPermissionDenied"], failure.ErrorMessage);
            Assert.Empty(service.CurrentRun!.FailedFingerprints);
            Assert.Empty(failure.OutputPath);
            File.SetUnixFileMode(path, mode);
            await recovered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(2, attempts);
            Assert.Equal(2, service.History.Count);
            Assert.Equal(fingerprint, CreateTestFingerprint(path));
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path));
        }
        finally
        {
            File.SetUnixFileMode(path, mode);
        }
    }

    [Fact]
    public async Task FileReadiness_DenialIsReportedAfterTheFirstHistoryWriteFails()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
            return;

        var folder = Directory.CreateDirectory(Path.Join(_tempDir, "watch")).FullName;
        var path = Path.Join(folder, "a-locked.wav");
        File.WriteAllBytes(path, [1]);
        File.WriteAllBytes(Path.Join(folder, "b-ready.wav"), [2]);
        var mode = File.GetUnixFileMode(path);
        var writes = 0;
        await using var service = new WatchFolderService(
            Path.Join(_tempDir, "data"),
            static (workers, timeout) => workers.WaitAsync(timeout),
            (target, contents) =>
            {
                if (Path.GetFileName(target) == "watch-folder-history.json" && ++writes == 1)
                    throw new IOException("history temporarily unavailable");
                AtomicFileWrite.WriteAllText(target, contents);
            })
        {
            // ReSharper disable once UsingStatementResourceInitializationExpression -- setting a constant cannot throw.
            QuietTime = TimeSpan.FromMilliseconds(100),
        };
        var firstPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.FileProcessed += (_, item) =>
        {
            switch (item.FileName)
            {
                case "b-ready.wav": firstPass.TrySetResult(); break;
                case "c-rescan.wav": secondPass.TrySetResult(); break;
            }
        };
        try
        {
            File.SetUnixFileMode(path, UnixFileMode.None);
            service.Start(CreateOptions(folder, Path.Join(_tempDir, "out")), TranscribeAsync);
            await firstPass.Task.WaitAsync(TimeSpan.FromSeconds(5));
            File.WriteAllBytes(Path.Join(folder, "c-rescan.wav"), [3]);
            await secondPass.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var failure = Assert.Single(service.History, item => !item.Success);
            Assert.Equal("a-locked.wav", failure.FileName);
            Assert.Equal(Loc.Instance["FileTranscription.WatchFolderPermissionDenied"], failure.ErrorMessage);
            Assert.Empty(service.CurrentRun!.FailedFingerprints);
        }
        finally
        {
            File.SetUnixFileMode(path, mode);
        }
    }

    [Fact]
    public async Task FileReadiness_DenialIsAnnouncedWhenOnlyTheHistoryDirectorySyncFails()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
            return;

        var folder = Directory.CreateDirectory(Path.Join(_tempDir, "watch")).FullName;
        var path = Path.Join(folder, "a-locked.wav");
        File.WriteAllBytes(path, [1]);
        var mode = File.GetUnixFileMode(path);
        var data = Directory.CreateDirectory(Path.Join(_tempDir, "data")).FullName;
        var dataMode = File.GetUnixFileMode(data);
        await using var service = new WatchFolderService(data);
        var processed = new TaskCompletionSource<WatchFolderHistoryItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.FileProcessed += (_, item) => processed.TrySetResult(item);
        service.StateChanged += (_, _) =>
        {
            // ReSharper disable once AccessToDisposedClosure -- the subscriber only runs while the service is alive.
            if (service.History.Count > 0)
                shown.TrySetResult();
        };
        try
        {
            File.SetUnixFileMode(path, UnixFileMode.None);
            // Files can still be written here, but the folder cannot be opened to sync it.
            File.SetUnixFileMode(data, UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            service.Start(CreateOptions(folder, Path.Join(_tempDir, "out")), TranscribeAsync);

            var item = await processed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await shown.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(item.Success);
            Assert.Equal("a-locked.wav", item.FileName);
            Assert.Equal(item.Id, Assert.Single(service.History).Id);
        }
        finally
        {
            File.SetUnixFileMode(data, dataMode);
            File.SetUnixFileMode(path, mode);
        }
    }

    [Theory]
    [InlineData("decode")]
    [InlineData("provider")]
    [InlineData("export")]
    [UnsupportedOSPlatform("windows")]
    public async Task FileReadiness_OrdinaryFailuresStillSuppressRetries(string stage)
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
            return;

        var folder = Directory.CreateDirectory(Path.Join(_tempDir, "watch")).FullName;
        var output = Directory.CreateDirectory(Path.Join(_tempDir, "out")).FullName;
        var path = Path.Join(folder, "meeting.wav");
        File.WriteAllBytes(path, [1]);
        var mode = File.GetUnixFileMode(path);
        var outputMode = File.GetUnixFileMode(output);
        await using var service = new WatchFolderService(Path.Join(_tempDir, "data"));
        try
        {
            var result = await StartAndWaitForProcessedItemsAsync(service, 1, CreateOptions(folder, output),
                (request, ct) =>
                {
                    if (stage == "decode")
                        throw new AudioDecodeException("invalid audio");

                    File.SetUnixFileMode(path, UnixFileMode.None);
                    if (stage == "provider")
                        throw new InvalidOperationException("provider failed");

                    File.SetUnixFileMode(output, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                    return TranscribeAsync(request, ct);
                });

            var failure = Assert.Single(result);
            Assert.False(failure.Success);
            Assert.NotEqual(Loc.Instance["FileTranscription.WatchFolderPermissionDenied"], failure.ErrorMessage);
            Assert.Equal(CreateTestFingerprint(path), Assert.Single(service.CurrentRun!.FailedFingerprints));
            Assert.True(File.Exists(path));
        }
        finally
        {
            File.SetUnixFileMode(path, mode);
            File.SetUnixFileMode(output, outputMode);
        }
    }

    [Fact]
    public async Task FileReadiness_BusySourceDoesNotHoldUpTheQueueOrProduceFailureHistory()
    {
        var folder = Directory.CreateDirectory(Path.Join(_tempDir, "watch")).FullName;
        var output = Path.Join(_tempDir, "output");
        var path = Path.Join(folder, "a-recording.wav");
        await using var service = new WatchFolderService(Path.Join(_tempDir, "data"));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.FileProcessed += (_, item) =>
        {
            if (item is { Success: true, FileName: "b-ready.wav" })
                ready.TrySetResult();
            if (item is { Success: true, FileName: "a-recording.wav" })
                complete.TrySetResult();
        };
        await using (var writer = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            writer.WriteByte(1);
            writer.Flush();
            File.WriteAllBytes(Path.Join(folder, "b-ready.wav"), [2]);
            service.Start(CreateOptions(folder, output), TranscribeAsync);

            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal("b-ready.wav", Assert.Single(service.History).FileName);
            Assert.Empty(service.CurrentRun!.FailedFingerprints);
            Assert.False(File.Exists(Path.Join(output, "a-recording.txt")));
            writer.WriteByte(3);
        }

        await complete.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, service.History.Count);
        Assert.All(service.History, item => Assert.True(item.Success, item.ErrorMessage));
        Assert.Equal(new byte[] { 1, 3 }, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task Restart_WhenPrimaryFingerprintStoreIsCorrupt_RecoversBackupAndSkipsRetainedSource()
    {
        var watchPath = Path.Join(_tempDir, "recovery-watch");
        var outputPath = Path.Join(_tempDir, "recovery-output");
        var dataPath = Path.Join(_tempDir, "recovery-data");
        Directory.CreateDirectory(watchPath);
        Directory.CreateDirectory(outputPath);
        File.WriteAllBytes(Path.Join(watchPath, "a.wav"), [1, 2, 3]);
        File.WriteAllBytes(Path.Join(watchPath, "b.wav"), [4, 5, 6]);
        string retainedPath;
        string priorPath;

        var initialService = new WatchFolderService(dataPath);
        WatchFolderService.WatchFolderRun? initialRun = null;
        try
        {
            var initialItems = await StartAndWaitForProcessedItemsAsync(
                initialService,
                expectedCount: 2,
                CreateOptions(watchPath, outputPath)
            );
            initialRun = initialService.CurrentRun;
            Assert.NotNull(initialRun);
            Assert.All(initialItems, item => Assert.True(item.Success, item.ErrorMessage));
            // The backup holds only the file processed first, which can be either one.
            retainedPath = Path.Join(watchPath, initialItems[0].FileName);
            priorPath = Path.Join(watchPath, initialItems[1].FileName);
        }
        finally
        {
            if (initialService.CurrentRun is not null)
            {
                await initialService.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
            }

            if (initialRun is not null)
            {
                await initialRun.WorkerCompletion.WaitAsync(TimeSpan.FromSeconds(15));
            }

            await initialService.DisposeAsync();
        }

        var primaryPath = Path.Join(dataPath, "watch-folder-processed.json");
        var backupPath = primaryPath + ".bak";
        var retainedFingerprint = CreateTestFingerprint(retainedPath);
        var backupFingerprints = ReadFingerprints(backupPath);
        Assert.Equal(retainedFingerprint, Assert.Single(backupFingerprints));

        File.WriteAllText(primaryPath, "{ definitely-not-json");
        File.Delete(priorPath);
        var freshPath = Path.Join(watchPath, "c-fresh.wav");

        var freshProcessed = new TaskCompletionSource<WatchFolderHistoryItem>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var calls = new ConcurrentQueue<string>();
        var recoveredService = new WatchFolderService(dataPath);
        WatchFolderService.WatchFolderRun? recoveredRun = null;
        recoveredService.FileProcessed += (_, item) =>
        {
            if (string.Equals(item.FileName, "c-fresh.wav", StringComparison.Ordinal))
            {
                freshProcessed.TrySetResult(item);
            }
        };

        try
        {
            recoveredService.Start(
                CreateOptions(watchPath, outputPath),
                (request, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    calls.Enqueue(Path.GetFileName(request.FilePath));
                    return Task.FromResult(CreateResult(request));
                }
            );
            recoveredRun = recoveredService.CurrentRun;
            Assert.NotNull(recoveredRun);
            // Checked before the fresh file exists: a retry could otherwise come after it, unseen.
            Assert.Empty(recoveredRun.QueuedFiles);
            File.WriteAllBytes(freshPath, [7, 8, 9]);

            var item = await freshProcessed.Task.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.True(item.Success, item.ErrorMessage);
            Assert.Equal(["c-fresh.wav"], calls);
            var persisted = ReadFingerprints(primaryPath);
            Assert.Equal(2, persisted.Count);
            Assert.Contains(retainedFingerprint, persisted);
            Assert.Contains(CreateTestFingerprint(freshPath), persisted);
            Assert.Equal(retainedFingerprint, Assert.Single(ReadFingerprints(backupPath)));
        }
        finally
        {
            if (recoveredService.CurrentRun is not null)
            {
                await recoveredService.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
            }

            if (recoveredRun is not null)
            {
                await recoveredRun.WorkerCompletion.WaitAsync(TimeSpan.FromSeconds(15));
            }

            await recoveredService.DisposeAsync();
        }
    }

    [Fact]
    public async Task Restart_WhenBothFingerprintGenerationsAreCorrupt_StartsWithEmptySetAndRebuildsStore()
    {
        var watchPath = Path.Join(_tempDir, "both-corrupt-watch");
        var outputPath = Path.Join(_tempDir, "both-corrupt-output");
        var dataPath = Path.Join(_tempDir, "both-corrupt-data");
        Directory.CreateDirectory(watchPath);
        Directory.CreateDirectory(outputPath);
        Directory.CreateDirectory(dataPath);
        File.WriteAllBytes(Path.Join(watchPath, "a-first.wav"), [1, 2, 3]);
        File.WriteAllBytes(Path.Join(watchPath, "b-second.wav"), [4, 5, 6]);
        var primaryPath = Path.Join(dataPath, "watch-folder-processed.json");
        var backupPath = primaryPath + ".bak";
        File.WriteAllText(primaryPath, "{ corrupt-primary");
        File.WriteAllText(backupPath, "[ corrupt-backup");

        var twoItemsProcessed = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var calls = new ConcurrentQueue<string>();
        var processed = new ConcurrentQueue<WatchFolderHistoryItem>();
        var service = new WatchFolderService(dataPath);
        WatchFolderService.WatchFolderRun? run = null;
        service.FileProcessed += (_, item) =>
        {
            processed.Enqueue(item);
            if (processed.Count >= 2)
            {
                twoItemsProcessed.TrySetResult(true);
            }
        };

        try
        {
            service.Start(
                CreateOptions(watchPath, outputPath),
                (request, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    calls.Enqueue(Path.GetFileName(request.FilePath));
                    return Task.FromResult(CreateResult(request));
                }
            );
            run = service.CurrentRun;
            Assert.NotNull(run);

            await twoItemsProcessed.Task.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.True(service.IsRunning);
            // A queue pass that starts between the two enqueues puts the first file behind the second.
            Assert.Equal(["a-first.wav", "b-second.wav"], calls.Order(StringComparer.Ordinal));
            Assert.All(processed, item => Assert.True(item.Success, item.ErrorMessage));
            var primaryFingerprints = ReadFingerprints(primaryPath);
            var backupFingerprints = ReadFingerprints(backupPath);
            Assert.Equal(2, primaryFingerprints.Count);
            Assert.Single(backupFingerprints);
            Assert.All(
                backupFingerprints,
                fingerprint => Assert.Contains(fingerprint, primaryFingerprints)
            );
        }
        finally
        {
            if (service.CurrentRun is not null)
            {
                await service.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
            }

            if (run is not null)
            {
                await run.WorkerCompletion.WaitAsync(TimeSpan.FromSeconds(15));
            }

            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task ProcessFile_WhenFingerprintCommitFails_RecordsFailureAndRollsBackInMemoryFingerprint()
    {
        var watchPath = Path.Join(_tempDir, "commit-failure-watch");
        var outputPath = Path.Join(_tempDir, "commit-failure-output");
        var dataPath = Path.Join(_tempDir, "commit-failure-data");
        Directory.CreateDirectory(watchPath);
        Directory.CreateDirectory(outputPath);
        var sourcePath = Path.Join(watchPath, "retained.wav");
        File.WriteAllBytes(sourcePath, [1, 2, 3]);

        var firstFailure = new TaskCompletionSource<WatchFolderHistoryItem>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var secondFailure = new TaskCompletionSource<WatchFolderHistoryItem>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var calls = new ConcurrentQueue<string>();
        var failures = new ConcurrentQueue<WatchFolderHistoryItem>();
        var service = new WatchFolderService(
            dataPath,
            static (workers, timeout) => workers.WaitAsync(timeout),
            // Fail only the fingerprint store: both stores share this writer, and failing every
            // write would also swallow the history item that carries the failure to FileProcessed.
            (path, contents) =>
            {
                if (
                    Path.GetFileName(path)
                        .StartsWith("watch-folder-processed", StringComparison.Ordinal)
                )
                {
                    throw new IOException("Simulated fingerprint atomic-write failure.");
                }

                AtomicFileWrite.WriteAllText(path, contents);
            }
        );
        WatchFolderService.WatchFolderRun? firstRun = null;
        WatchFolderService.WatchFolderRun? secondRun = null;
        service.FileProcessed += (_, item) =>
        {
            if (item.Success)
            {
                return;
            }

            failures.Enqueue(item);
            // ReSharper disable once ConvertIfStatementToSwitchStatement -- a two-case switch on the count would be more verbose without adding clarity.
            if (failures.Count == 1)
            {
                firstFailure.TrySetResult(item);
            }
            else if (failures.Count == 2)
            {
                secondFailure.TrySetResult(item);
            }
        };

        try
        {
            service.Start(
                CreateOptions(watchPath, outputPath),
                TranscribeAndCountAsync
            );
            firstRun = service.CurrentRun;
            Assert.NotNull(firstRun);

            var firstItem = await firstFailure.Task.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.False(firstItem.Success);
            Assert.Contains(
                "persist watch folder processed fingerprints",
                firstItem.ErrorMessage,
                StringComparison.OrdinalIgnoreCase
            );
            Assert.Single(firstRun.FailedFingerprints);
            Assert.False(
                File.Exists(Path.Join(dataPath, "watch-folder-processed.json"))
            );

            await service.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await firstRun.WorkerCompletion.WaitAsync(TimeSpan.FromSeconds(15));

            service.Start(
                CreateOptions(watchPath, outputPath),
                TranscribeAndCountAsync
            );
            secondRun = service.CurrentRun;
            Assert.NotNull(secondRun);

            var secondItem = await secondFailure.Task.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.False(secondItem.Success);
            Assert.Equal(["retained.wav", "retained.wav"], calls);
            Assert.Equal(2, failures.Count);
            Assert.Single(secondRun.FailedFingerprints);
            Assert.All(service.History, item => Assert.False(item.Success));
            Assert.False(
                File.Exists(Path.Join(dataPath, "watch-folder-processed.json"))
            );
        }
        finally
        {
            if (service.CurrentRun is not null)
            {
                await service.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
            }

            if (firstRun is not null)
            {
                await firstRun.WorkerCompletion.WaitAsync(TimeSpan.FromSeconds(15));
            }

            if (secondRun is not null)
            {
                await secondRun.WorkerCompletion.WaitAsync(TimeSpan.FromSeconds(15));
            }

            await service.DisposeAsync();
        }

        return;

        Task<WatchFolderTranscriptionResult> TranscribeAndCountAsync(
            WatchFolderTranscriptionRequest request,
            CancellationToken ct
        )
        {
            ct.ThrowIfCancellationRequested();
            calls.Enqueue(Path.GetFileName(request.FilePath));
            return Task.FromResult(CreateResult(request));
        }
    }

    [Fact]
    public async Task ProcessFile_WhenReadinessRecoversWithinRetryBound_ProcessesWithoutFailedFingerprint()
    {
        var watchPath = Path.Join(_tempDir, "readiness-recovers-watch");
        var outputPath = Path.Join(_tempDir, "readiness-recovers-output");
        var dataPath = Path.Join(_tempDir, "readiness-recovers-data");
        Directory.CreateDirectory(watchPath);
        Directory.CreateDirectory(outputPath);
        File.WriteAllBytes(Path.Join(watchPath, "waiting.wav"), [1, 2, 3]);
        var processed = new TaskCompletionSource<WatchFolderHistoryItem>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var delays = new ConcurrentQueue<TimeSpan>();
        var attempts = 0;
        var service = new WatchFolderService(
            dataPath,
            readinessRetryDelay: (delay, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                delays.Enqueue(delay);
                return Task.CompletedTask;
            }
        );
        WatchFolderService.WatchFolderRun? run = null;
        service.FileProcessed += (_, item) => processed.TrySetResult(item);

        try
        {
            service.Start(
                CreateOptions(watchPath, outputPath),
                (request, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    var attempt = Interlocked.Increment(ref attempts);
                    return attempt < WatchFolderService.ReadinessRetryAttemptLimit
                        ? Task.FromException<WatchFolderTranscriptionResult>(
                            new WatchFolderNotReadyException(
                                $"Capabilities unavailable on attempt {attempt}."
                            )
                        )
                        : Task.FromResult(CreateResult(request));
                }
            );
            run = service.CurrentRun;
            Assert.NotNull(run);

            var item = await processed.Task.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.True(item.Success, item.ErrorMessage);
            Assert.Equal(WatchFolderService.ReadinessRetryAttemptLimit, attempts);
            Assert.Equal(
                [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)],
                delays
            );
            Assert.Empty(run.FailedFingerprints);
            Assert.Same(item, Assert.Single(service.History));
            Assert.True(File.Exists(Path.Join(outputPath, "waiting.txt")));
        }
        finally
        {
            if (service.CurrentRun is not null)
            {
                await service.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
            }

            if (run is not null)
            {
                await run.WorkerCompletion.WaitAsync(TimeSpan.FromSeconds(15));
            }

            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task ProcessFile_WhenReadinessRetriesAreExhausted_RecordsSingleFailure()
    {
        var watchPath = Path.Join(_tempDir, "readiness-exhausted-watch");
        var outputPath = Path.Join(_tempDir, "readiness-exhausted-output");
        var dataPath = Path.Join(_tempDir, "readiness-exhausted-data");
        Directory.CreateDirectory(watchPath);
        Directory.CreateDirectory(outputPath);
        File.WriteAllBytes(Path.Join(watchPath, "waiting.wav"), [1, 2, 3]);
        var completion = new TaskCompletionSource<WatchFolderHistoryItem>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var processed = new ConcurrentQueue<WatchFolderHistoryItem>();
        var delays = new ConcurrentQueue<TimeSpan>();
        var attempts = 0;
        var service = new WatchFolderService(
            dataPath,
            readinessRetryDelay: (delay, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                delays.Enqueue(delay);
                return Task.CompletedTask;
            }
        );
        WatchFolderService.WatchFolderRun? run = null;
        service.FileProcessed += (_, item) =>
        {
            processed.Enqueue(item);
            completion.TrySetResult(item);
        };

        try
        {
            service.Start(
                CreateOptions(watchPath, outputPath),
                (_, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    Interlocked.Increment(ref attempts);
                    return Task.FromException<WatchFolderTranscriptionResult>(
                        new WatchFolderNotReadyException("Capabilities are still unavailable.")
                    );
                }
            );
            run = service.CurrentRun;
            Assert.NotNull(run);

            var item = await completion.Task.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.False(item.Success);
            Assert.Equal("Capabilities are still unavailable.", item.ErrorMessage);
            Assert.Equal(WatchFolderService.ReadinessRetryAttemptLimit, attempts);
            Assert.Equal(
                [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)],
                delays
            );
            Assert.Single(run.FailedFingerprints);
            Assert.Same(item, Assert.Single(service.History));
            Assert.Same(item, Assert.Single(processed));
            Assert.False(File.Exists(Path.Join(outputPath, "waiting.txt")));
        }
        finally
        {
            if (service.CurrentRun is not null)
            {
                await service.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
            }

            if (run is not null)
            {
                await run.WorkerCompletion.WaitAsync(TimeSpan.FromSeconds(15));
            }

            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task ProcessFile_WhenFailureIsNotReadiness_DoesNotRetry()
    {
        var watchPath = Path.Join(_tempDir, "ordinary-failure-watch");
        var outputPath = Path.Join(_tempDir, "ordinary-failure-output");
        var dataPath = Path.Join(_tempDir, "ordinary-failure-data");
        Directory.CreateDirectory(watchPath);
        Directory.CreateDirectory(outputPath);
        File.WriteAllBytes(Path.Join(watchPath, "broken.wav"), [1, 2, 3]);
        var completion = new TaskCompletionSource<WatchFolderHistoryItem>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var processed = new ConcurrentQueue<WatchFolderHistoryItem>();
        var delays = new ConcurrentQueue<TimeSpan>();
        var attempts = 0;
        var service = new WatchFolderService(
            dataPath,
            readinessRetryDelay: (delay, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                delays.Enqueue(delay);
                return Task.CompletedTask;
            }
        );
        WatchFolderService.WatchFolderRun? run = null;
        service.FileProcessed += (_, item) =>
        {
            processed.Enqueue(item);
            completion.TrySetResult(item);
        };

        try
        {
            service.Start(
                CreateOptions(watchPath, outputPath),
                (_, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    Interlocked.Increment(ref attempts);
                    return Task.FromException<WatchFolderTranscriptionResult>(
                        new InvalidOperationException("Ordinary transcription failure.")
                    );
                }
            );
            run = service.CurrentRun;
            Assert.NotNull(run);

            var item = await completion.Task.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.False(item.Success);
            Assert.Equal("Ordinary transcription failure.", item.ErrorMessage);
            Assert.Equal(1, attempts);
            Assert.Empty(delays);
            Assert.Single(run.FailedFingerprints);
            Assert.Same(item, Assert.Single(service.History));
            Assert.Same(item, Assert.Single(processed));
        }
        finally
        {
            if (service.CurrentRun is not null)
            {
                await service.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
            }

            if (run is not null)
            {
                await run.WorkerCompletion.WaitAsync(TimeSpan.FromSeconds(15));
            }

            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task Restart_AfterTruncatedPrimaryWrite_RecoversBackupAndPublishesCompleteStore()
    {
        var watchPath = Path.Join(_tempDir, "torn-write-watch");
        var outputPath = Path.Join(_tempDir, "torn-write-output");
        var dataPath = Path.Join(_tempDir, "torn-write-data");
        Directory.CreateDirectory(watchPath);
        Directory.CreateDirectory(outputPath);
        Directory.CreateDirectory(dataPath);
        var retainedPath = Path.Join(watchPath, "a-retained.wav");
        var freshPath = Path.Join(watchPath, "z-fresh.wav");
        File.WriteAllBytes(retainedPath, [1, 2, 3]);

        var retainedFingerprint = CreateTestFingerprint(retainedPath);
        var primaryPath = Path.Join(dataPath, "watch-folder-processed.json");
        var backupPath = primaryPath + ".bak";
        File.WriteAllText(
            backupPath,
            JsonSerializer.Serialize(new[] { retainedFingerprint })
        );
        var completePrimary = JsonSerializer.Serialize(
            new[] { retainedFingerprint, "newer-generation-fingerprint" }
        );
        File.WriteAllText(primaryPath, completePrimary[..(completePrimary.Length / 2)]);

        var freshProcessed = new TaskCompletionSource<WatchFolderHistoryItem>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var calls = new ConcurrentQueue<string>();
        var service = new WatchFolderService(dataPath);
        WatchFolderService.WatchFolderRun? run = null;
        service.FileProcessed += (_, item) =>
        {
            if (string.Equals(item.FileName, "z-fresh.wav", StringComparison.Ordinal))
            {
                freshProcessed.TrySetResult(item);
            }
        };

        try
        {
            service.Start(
                CreateOptions(watchPath, outputPath),
                (request, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    calls.Enqueue(Path.GetFileName(request.FilePath));
                    return Task.FromResult(CreateResult(request));
                }
            );
            run = service.CurrentRun;
            Assert.NotNull(run);
            // Checked before the fresh file exists: a retry could otherwise come after it, unseen.
            Assert.Empty(run.QueuedFiles);
            File.WriteAllBytes(freshPath, [4, 5, 6]);

            var item = await freshProcessed.Task.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.True(item.Success, item.ErrorMessage);
            Assert.Equal(["z-fresh.wav"], calls);
            var primaryFingerprints = ReadFingerprints(primaryPath);
            Assert.Equal(2, primaryFingerprints.Count);
            Assert.Contains(retainedFingerprint, primaryFingerprints);
            Assert.Contains(CreateTestFingerprint(freshPath), primaryFingerprints);
            Assert.Equal(retainedFingerprint, Assert.Single(ReadFingerprints(backupPath)));
            Assert.Empty(Directory.EnumerateFiles(dataPath, "*.tmp"));
        }
        finally
        {
            if (service.CurrentRun is not null)
            {
                await service.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
            }

            if (run is not null)
            {
                await run.WorkerCompletion.WaitAsync(TimeSpan.FromSeconds(15));
            }

            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task Start_WhenSourceBasenamesCollide_CommitsDistinctExportsBeforeDeletingSources()
    {
        var watchPath = Path.Join(_tempDir, "watch");
        var outputPath = Path.Join(_tempDir, "output");
        Directory.CreateDirectory(watchPath);
        Directory.CreateDirectory(outputPath);
        var wavPath = Path.Join(watchPath, "meeting.wav");
        var mp3Path = Path.Join(watchPath, "meeting.mp3");
        File.WriteAllBytes(wavPath, [1, 2, 3]);
        File.WriteAllBytes(mp3Path, [4, 5, 6]);

        await using var service = new WatchFolderService(Path.Join(_tempDir, "data"));
        var processed = await StartAndWaitForProcessedItemsAsync(
            service,
            expectedCount: 2,
            new WatchFolderOptions(
                watchPath,
                outputPath,
                WatchFolderOutputFormat.Markdown,
                DeleteSource: true
            )
        );
        service.Stop();

        Assert.All(processed, item => Assert.True(item.Success, item.ErrorMessage));
        Assert.Equal(
            [Path.Join(outputPath, "meeting (1).md"), Path.Join(outputPath, "meeting.md")],
            processed.Select(item => item.OutputPath).Order(StringComparer.Ordinal)
        );
        Assert.All(processed, item => Assert.True(File.Exists(item.OutputPath)));
        Assert.False(File.Exists(wavPath));
        Assert.False(File.Exists(mp3Path));
    }

    [Theory]
    [InlineData(WatchFolderOutputFormat.Markdown, "", "")]
    [InlineData(WatchFolderOutputFormat.PlainText, " \n\t", " ")]
    [InlineData(WatchFolderOutputFormat.Srt, "", "")]
    [InlineData(WatchFolderOutputFormat.Srt, "", null)]
    [InlineData(WatchFolderOutputFormat.Srt, "Hello", "")]
    [InlineData(WatchFolderOutputFormat.Vtt, " ", " ")]
    [InlineData(WatchFolderOutputFormat.Vtt, "Hello", " ")]
    public async Task DeleteSource_WhenNoTextIsRecognized_KeepsRecordingAndDoesNotRetryAfterRestart(
        WatchFolderOutputFormat format,
        string text,
        string? cueText
    )
    {
        var watchPath = Path.Join(_tempDir, "watch");
        var outputPath = Path.Join(_tempDir, "output");
        var dataPath = Path.Join(_tempDir, "data");
        Directory.CreateDirectory(watchPath);
        var emptyPath = Path.Join(watchPath, "a-silent.wav");
        File.WriteAllBytes(emptyPath, [1, 2, 3]);
        var options = new WatchFolderOptions(watchPath, outputPath, format, DeleteSource: true);
        var transcribed = new ConcurrentQueue<string>();

        await using (var service = new WatchFolderService(dataPath))
        {
            var item = Assert.Single(
                await StartAndWaitForProcessedItemsAsync(service, 1, options, Transcribe)
            );

            Assert.True(File.Exists(emptyPath), "The recording was deleted.");
            Assert.True(item.ShowsWarning, item.ErrorMessage);
            Assert.Equal(Loc.Instance["FileTranscription.NoTextRecognized"], item.ErrorMessage);
            Assert.Empty(item.OutputPath);
            Assert.Empty(Directory.EnumerateFiles(outputPath));
        }

        var spokenPath = Path.Join(watchPath, "b-spoken.wav");
        var spokenProcessed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var restarted = new WatchFolderService(dataPath);
        restarted.FileProcessed += (_, _) => spokenProcessed.TrySetResult();
        restarted.Start(options, Transcribe);
        // Checked before the spoken file exists: a retry could otherwise come after it, unseen.
        Assert.Empty(restarted.CurrentRun!.QueuedFiles);
        File.WriteAllBytes(spokenPath, [4, 5, 6]);
        await spokenProcessed.Task.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(["a-silent.wav", "b-spoken.wav"], transcribed);
        Assert.True(File.Exists(emptyPath));
        Assert.False(File.Exists(spokenPath));
        return;

        Task<WatchFolderTranscriptionResult> Transcribe(
            WatchFolderTranscriptionRequest request,
            CancellationToken ct
        )
        {
            var isEmpty = request.FilePath == emptyPath;
            transcribed.Enqueue(Path.GetFileName(request.FilePath));
            return Task.FromResult(
                CreateResult(request) with
                {
                    Text = isEmpty ? text : "Hello",
                    Segments = isEmpty && cueText is null
                        ? []
                        : [new TranscriptionSegment(isEmpty ? cueText! : "Hello", 0, 1)],
                }
            );
        }
    }

    [Fact]
    public async Task DeleteSource_WhenOnlyCuesHaveText_WritesSubtitlesAndDeletesRecording()
    {
        var watchPath = Path.Join(_tempDir, "watch");
        var outputPath = Path.Join(_tempDir, "output");
        Directory.CreateDirectory(watchPath);
        var sourcePath = Path.Join(watchPath, "meeting.wav");
        File.WriteAllBytes(sourcePath, [1, 2, 3]);

        await using var service = new WatchFolderService(Path.Join(_tempDir, "data"));
        var item = Assert.Single(
            await StartAndWaitForProcessedItemsAsync(
                service,
                1,
                new WatchFolderOptions(watchPath, outputPath, WatchFolderOutputFormat.Srt, DeleteSource: true),
                (request, _) => Task.FromResult(
                    CreateResult(request) with
                    {
                        Text = "",
                        Segments = [new TranscriptionSegment("Hello", 0, 1)],
                    }
                )
            )
        );

        Assert.Null(item.ErrorMessage);
        Assert.Contains("Hello", File.ReadAllText(item.OutputPath), StringComparison.Ordinal);
        Assert.False(File.Exists(sourcePath));
    }

    [Fact]
    public async Task Start_WithCaseDistinctFileNames_ProcessesBothFiles()
    {
        var watchPath = Path.Join(_tempDir, "case-distinct-watch");
        var outputPath = Path.Join(_tempDir, "case-distinct-output");
        var dataPath = Path.Join(_tempDir, "case-distinct-data");
        Directory.CreateDirectory(watchPath);
        Directory.CreateDirectory(outputPath);
        var upperCasePath = Path.Join(watchPath, "Meeting.wav");
        var lowerCasePath = Path.Join(watchPath, "meeting.wav");
        File.WriteAllBytes(upperCasePath, [1, 2, 3]);
        File.WriteAllBytes(lowerCasePath, [4, 5, 6]);
        File.SetLastWriteTimeUtc(upperCasePath, DateTime.UtcNow.AddMinutes(-1));
        File.SetLastWriteTimeUtc(lowerCasePath, File.GetLastWriteTimeUtc(upperCasePath));

        var twoItemsProcessed = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var processed = new ConcurrentQueue<WatchFolderHistoryItem>();
        var service = new WatchFolderService(dataPath);
        WatchFolderService.WatchFolderRun? run = null;
        service.FileProcessed += (_, item) =>
        {
            processed.Enqueue(item);
            if (processed.Count >= 2)
            {
                twoItemsProcessed.TrySetResult(true);
            }
        };

        try
        {
            service.Start(CreateOptions(watchPath, outputPath), TranscribeAsync);
            run = service.CurrentRun;
            Assert.NotNull(run);

            await twoItemsProcessed.Task.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.Equal(2, processed.Count);
            Assert.Equal(2, service.History.Count);
            Assert.All(processed, item => Assert.True(item.Success, item.ErrorMessage));
            Assert.Equal(
                ["Meeting.wav", "meeting.wav"],
                service.History.Select(item => item.FileName).Order(StringComparer.Ordinal)
            );
            Assert.Equal(
                [Path.Join(outputPath, "Meeting.txt"), Path.Join(outputPath, "meeting.txt")],
                processed.Select(item => item.OutputPath).Order(StringComparer.Ordinal)
            );
            Assert.Equal(
                "Transcribed Meeting.wav",
                File.ReadAllText(Path.Join(outputPath, "Meeting.txt"))
            );
            Assert.Equal(
                "Transcribed meeting.wav",
                File.ReadAllText(Path.Join(outputPath, "meeting.txt"))
            );
        }
        finally
        {
            if (service.CurrentRun is not null)
            {
                await service.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
            }

            if (run is not null)
            {
                await run.WorkerCompletion.WaitAsync(TimeSpan.FromSeconds(15));
            }

            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task FailedFingerprint_ForCaseDistinctPath_DoesNotSuppressOtherFile()
    {
        var watchPath = Path.Join(_tempDir, "case-distinct-failure-watch");
        var outputPath = Path.Join(_tempDir, "case-distinct-failure-output");
        var dataPath = Path.Join(_tempDir, "case-distinct-failure-data");
        Directory.CreateDirectory(watchPath);
        Directory.CreateDirectory(outputPath);
        var upperCasePath = Path.Join(watchPath, "Meeting.wav");
        var lowerCasePath = Path.Join(watchPath, "meeting.wav");
        File.WriteAllBytes(upperCasePath, [1, 2, 3]);
        File.SetLastWriteTimeUtc(upperCasePath, DateTime.UtcNow.AddMinutes(-1));

        var failureRecorded = new TaskCompletionSource<WatchFolderHistoryItem>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var lowerCaseProcessed = new TaskCompletionSource<WatchFolderHistoryItem>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var service = new WatchFolderService(dataPath);
        WatchFolderService.WatchFolderRun? run = null;
        service.FileProcessed += (_, item) =>
        {
            // ReSharper disable once ConvertIfStatementToSwitchStatement -- compound success/file-name conditions; there is no single value to switch on.
            if (
                !item.Success
                && string.Equals(item.FileName, "Meeting.wav", StringComparison.Ordinal)
            )
            {
                failureRecorded.TrySetResult(item);
            }
            else if (
                item.Success
                && string.Equals(item.FileName, "meeting.wav", StringComparison.Ordinal)
            )
            {
                lowerCaseProcessed.TrySetResult(item);
            }
        };

        try
        {
            service.Start(
                CreateOptions(watchPath, outputPath),
                (request, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    // ReSharper disable once ConvertIfStatementToReturnStatement -- fault-injection guard; the suggested ternary-throw buries the throw.
                    if (
                        string.Equals(
                            Path.GetFileName(request.FilePath),
                            "Meeting.wav",
                            StringComparison.Ordinal
                        )
                    )
                    {
                        throw new InvalidOperationException("Upper-case path failed.");
                    }

                    return Task.FromResult(CreateResult(request));
                }
            );
            run = service.CurrentRun;
            Assert.NotNull(run);

            var failedItem = await failureRecorded.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var failedFingerprint = Assert.Single(run.FailedFingerprints);
            Assert.StartsWith(
                $"{Path.GetFullPath(upperCasePath)}|",
                failedFingerprint,
                StringComparison.Ordinal
            );

            var stagedPath = Path.Join(_tempDir, "meeting-staged.wav");
            File.WriteAllBytes(stagedPath, [4, 5, 6]);
            File.SetLastWriteTimeUtc(stagedPath, File.GetLastWriteTimeUtc(upperCasePath));
            File.Move(stagedPath, lowerCasePath);

            var successfulItem = await lowerCaseProcessed.Task.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.False(failedItem.Success);
            Assert.Equal("Meeting.wav", failedItem.FileName);
            Assert.True(successfulItem.Success, successfulItem.ErrorMessage);
            Assert.Equal("meeting.wav", successfulItem.FileName);
            Assert.Equal(Path.Join(outputPath, "meeting.txt"), successfulItem.OutputPath);
            Assert.Equal(2, service.History.Count);
            Assert.Single(service.History, item => !item.Success);
            Assert.Single(service.History, item => item.Success);
            Assert.Equal(failedFingerprint, Assert.Single(run.FailedFingerprints));
            Assert.True(File.Exists(successfulItem.OutputPath));
            Assert.False(File.Exists(Path.Join(outputPath, "Meeting.txt")));
        }
        finally
        {
            if (service.CurrentRun is not null)
            {
                await service.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
            }

            if (run is not null)
            {
                await run.WorkerCompletion.WaitAsync(TimeSpan.FromSeconds(15));
            }

            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task Start_WhenUserExportsExist_PreservesBytesAndAdvancesSuffix()
    {
        var watchPath = Path.Join(_tempDir, "watch");
        var outputPath = Path.Join(_tempDir, "output");
        Directory.CreateDirectory(watchPath);
        Directory.CreateDirectory(outputPath);
        var sourcePath = Path.Join(watchPath, "meeting.wav");
        File.WriteAllBytes(sourcePath, [1, 2, 3]);
        var baseOutputPath = Path.Join(outputPath, "meeting.txt");
        var firstSuffixPath = Path.Join(outputPath, "meeting (1).txt");
        File.WriteAllBytes(baseOutputPath, [0, 1, 2, 255]);
        File.WriteAllBytes(firstSuffixPath, [255, 2, 1, 0]);
        var baseBytes = File.ReadAllBytes(baseOutputPath);
        var firstSuffixBytes = File.ReadAllBytes(firstSuffixPath);

        await using var service = new WatchFolderService(Path.Join(_tempDir, "data"));
        var processed = await StartAndWaitForProcessedItemsAsync(
            service,
            expectedCount: 1,
            new WatchFolderOptions(
                watchPath,
                outputPath,
                WatchFolderOutputFormat.PlainText,
                DeleteSource: false
            )
        );
        service.Stop();

        var item = Assert.Single(processed);
        Assert.True(item.Success, item.ErrorMessage);
        Assert.Equal(Path.Join(outputPath, "meeting (2).txt"), item.OutputPath);
        Assert.Equal("Transcribed meeting.wav", File.ReadAllText(item.OutputPath));
        Assert.Equal(baseBytes, File.ReadAllBytes(baseOutputPath));
        Assert.Equal(firstSuffixBytes, File.ReadAllBytes(firstSuffixPath));
    }

    [Fact]
    public async Task Start_WhenExportNameIsOccupiedByDirectory_AdvancesSuffix()
    {
        var watchPath = Path.Join(_tempDir, "watch");
        var outputPath = Path.Join(_tempDir, "output");
        Directory.CreateDirectory(watchPath);
        Directory.CreateDirectory(outputPath);
        var sourcePath = Path.Join(watchPath, "meeting.wav");
        File.WriteAllBytes(sourcePath, [1, 2, 3]);
        Directory.CreateDirectory(Path.Join(outputPath, "meeting.txt"));

        await using var service = new WatchFolderService(Path.Join(_tempDir, "data"));
        var processed = await StartAndWaitForProcessedItemsAsync(
            service,
            expectedCount: 1,
            new WatchFolderOptions(
                watchPath,
                outputPath,
                WatchFolderOutputFormat.PlainText,
                DeleteSource: false
            )
        );
        service.Stop();

        var item = Assert.Single(processed);
        Assert.True(item.Success, item.ErrorMessage);
        Assert.Equal(Path.Join(outputPath, "meeting (1).txt"), item.OutputPath);
        Assert.Equal("Transcribed meeting.wav", File.ReadAllText(item.OutputPath));
        Assert.True(Directory.Exists(Path.Join(outputPath, "meeting.txt")));
    }

    [Fact]
    public async Task ProviderCancellation_WithLiveRun_RecordsFailureAndContinuesQueue()
    {
        var watchPath = Path.Join(_tempDir, "provider-cancellation-watch");
        var outputPath = Path.Join(_tempDir, "provider-cancellation-output");
        var dataPath = Path.Join(_tempDir, "provider-cancellation-data");
        Directory.CreateDirectory(watchPath);
        Directory.CreateDirectory(outputPath);
        File.WriteAllBytes(Path.Join(watchPath, "a.wav"), [1, 2, 3]);
        File.WriteAllBytes(Path.Join(watchPath, "b.wav"), [4, 5, 6]);

        using var privateCancellation = new CancellationTokenSource();
        var timeoutEntered = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseTimeout = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var twoItemsProcessed = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var calls = new ConcurrentQueue<string>();
        var processed = new ConcurrentQueue<WatchFolderHistoryItem>();
        var service = new WatchFolderService(dataPath);
        WatchFolderService.WatchFolderRun? originalRun = null;
        service.FileProcessed += (_, item) =>
        {
            processed.Enqueue(item);
            if (processed.Count >= 2)
            {
                twoItemsProcessed.TrySetResult(true);
            }
        };

        try
        {
            service.Start(
                CreateOptions(watchPath, outputPath),
                async (request, ct) =>
                {
                    calls.Enqueue(Path.GetFileName(request.FilePath));
                    // Either file can come first. The first one times out, so the queue still has one left.
                    // ReSharper disable once InvertIf -- the positive form keeps the timeout case with the suppression comment it needs.
                    if (calls.Count == 1)
                    {
                        timeoutEntered.TrySetResult(ct);
                        await releaseTimeout.Task;
                        // ReSharper disable once AccessToDisposedClosure -- the finally awaits StopAsync/WorkerCompletion, so this callback finishes before the `using var privateCancellation` is disposed at scope end.
                        throw new OperationCanceledException(
                            "Provider request timed out.",
                            privateCancellation.Token
                        );
                    }

                    return CreateResult(request);
                }
            );

            originalRun = service.CurrentRun;
            Assert.NotNull(originalRun);
            var runToken = await timeoutEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.False(runToken.IsCancellationRequested);

            privateCancellation.Cancel();
            releaseTimeout.TrySetResult(true);
            await twoItemsProcessed.Task.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.Equal(["a.wav", "b.wav"], calls.Order());
            var timeoutName = calls.First();
            var nextName = calls.Last();
            var timeoutPath = Path.Join(watchPath, timeoutName);
            Assert.Equal(2, service.History.Count);
            Assert.Equal(2, processed.Count);

            var failedItem = Assert.Single(service.History, item => !item.Success);
            Assert.Equal(timeoutName, failedItem.FileName);
            Assert.Empty(failedItem.OutputPath);
            Assert.False(string.IsNullOrWhiteSpace(failedItem.ErrorMessage));
            Assert.Contains("timed out", failedItem.ErrorMessage, StringComparison.OrdinalIgnoreCase);

            var failedEvent = Assert.Single(processed, item => !item.Success);
            Assert.Same(failedItem, failedEvent);
            var failedFingerprint = Assert.Single(originalRun.FailedFingerprints);
            Assert.StartsWith(
                $"{Path.GetFullPath(timeoutPath)}|",
                failedFingerprint,
                StringComparison.Ordinal
            );

            var successfulItem = Assert.Single(service.History, item => item.Success);
            Assert.Equal(nextName, successfulItem.FileName);
            Assert.Equal(
                Path.Join(outputPath, Path.ChangeExtension(nextName, ".txt")),
                successfulItem.OutputPath
            );
            Assert.True(File.Exists(successfulItem.OutputPath));
            Assert.True(File.Exists(timeoutPath));
            Assert.False(
                File.Exists(Path.Join(outputPath, Path.ChangeExtension(timeoutName, ".txt")))
            );

            Assert.True(service.IsRunning);
            Assert.False(runToken.IsCancellationRequested);
            Assert.Same(originalRun, service.CurrentRun);
            Assert.Null(originalRun.WorkerFailure);
            Assert.False(originalRun.WorkerCompletion.IsFaulted);
            Assert.False(originalRun.WorkerCompletion.IsCompleted);
        }
        finally
        {
            privateCancellation.Cancel();
            releaseTimeout.TrySetResult(true);
            if (service.CurrentRun is not null)
            {
                await service.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
            }

            if (originalRun is not null)
            {
                await originalRun.WorkerCompletion.WaitAsync(TimeSpan.FromSeconds(15));
            }

            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task RunTokenCancellation_StopsQueueWithoutWorkerFailure()
    {
        var watchPath = Path.Join(_tempDir, "run-cancellation-watch");
        var outputPath = Path.Join(_tempDir, "run-cancellation-output");
        var dataPath = Path.Join(_tempDir, "run-cancellation-data");
        Directory.CreateDirectory(watchPath);
        Directory.CreateDirectory(outputPath);
        var sourcePath = Path.Join(watchPath, "canceled.wav");
        File.WriteAllBytes(sourcePath, [1, 2, 3]);

        var entered = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var processed = new ConcurrentQueue<WatchFolderHistoryItem>();
        var service = new WatchFolderService(dataPath);
        WatchFolderService.WatchFolderRun? run = null;
        service.FileProcessed += (_, item) => processed.Enqueue(item);

        try
        {
            service.Start(
                CreateOptions(watchPath, outputPath),
                async (request, ct) =>
                {
                    entered.TrySetResult(ct);
                    await release.Task.WaitAsync(ct);
                    return CreateResult(request);
                }
            );

            run = service.CurrentRun;
            Assert.NotNull(run);
            var handlerToken = await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            run.CancellationSource.Cancel();
            await run.WorkerCompletion.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.True(handlerToken.IsCancellationRequested);
            Assert.Empty(service.History);
            Assert.Empty(processed);
            Assert.Empty(run.FailedFingerprints);
            Assert.Null(run.WorkerFailure);
            Assert.True(run.WorkerCompletion.IsCompletedSuccessfully);
            Assert.True(File.Exists(sourcePath));
            Assert.False(File.Exists(Path.Join(outputPath, "canceled.txt")));
            Assert.False(File.Exists(Path.Join(dataPath, "watch-folder-processed.json")));

            await service.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            release.TrySetResult(true);
            if (service.CurrentRun is not null)
            {
                await service.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
            }

            if (run is not null)
            {
                await run.WorkerCompletion.WaitAsync(TimeSpan.FromSeconds(15));
            }

            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task QueueWorkerFault_IsObservedAndMarksCurrentRunUnhealthy()
    {
        var watchPath = Path.Join(_tempDir, "worker-fault-watch");
        var outputPath = Path.Join(_tempDir, "worker-fault-output");
        var dataPath = Path.Join(_tempDir, "worker-fault-data");
        Directory.CreateDirectory(watchPath);
        Directory.CreateDirectory(outputPath);

        var healthTransition = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var processed = new ConcurrentQueue<WatchFolderHistoryItem>();
        var service = new WatchFolderService(dataPath);
        WatchFolderService.WatchFolderRun? run = null;
        service.FileProcessed += (_, item) => processed.Enqueue(item);
        service.StateChanged += (_, _) =>
        {
            // ReSharper disable once AccessToModifiedClosure -- the handler deliberately reads the current `run` (assigned after Start) to correlate the transition with the active run.
            // ReSharper disable once InlineTemporaryVariable -- the snapshot is deliberate; inlining would re-introduce the modified-closure read it guards against.
            var observedRun = run;
            if (
                observedRun is not null
                && ReferenceEquals(service.CurrentRun, observedRun)
                && !service.IsRunning
            )
            {
                healthTransition.TrySetResult(true);
            }
        };

        try
        {
            service.Start(CreateOptions(watchPath, outputPath), TranscribeAsync);
            run = service.CurrentRun;
            Assert.NotNull(run);

            run.PendingFiles.Enqueue("\0");
            await healthTransition.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await run.WorkerCompletion.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.Same(run, service.CurrentRun);
            Assert.False(service.IsRunning);
            Assert.Null(service.WatchPath);
            Assert.Null(service.CurrentlyProcessing);
            Assert.True(run.CancellationSource.IsCancellationRequested);
            Assert.IsType<ArgumentException>(run.WorkerFailure, exactMatch: false);
            Assert.True(run.WorkerCompletion.IsCompletedSuccessfully);
            Assert.Empty(service.History);
            Assert.Empty(processed);
            Assert.Empty(run.FailedFingerprints);
            Assert.Empty(Directory.EnumerateFiles(outputPath));
            Assert.False(File.Exists(Path.Join(dataPath, "watch-folder-processed.json")));

            await service.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Null(service.CurrentRun);
        }
        finally
        {
            if (service.CurrentRun is not null)
            {
                await service.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
            }

            if (run is not null)
            {
                await run.WorkerCompletion.WaitAsync(TimeSpan.FromSeconds(15));
            }

            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task ShutdownDoesNotUnloadModelsUnderAnUnresponsiveWatcher()
    {
        var watch = Directory.CreateDirectory(Path.Join(_tempDir, "watch")).FullName;
        File.WriteAllBytes(Path.Join(watch, "blocked.wav"), [1, 2, 3]);
        var plugin = new Mock<ITranscriptionEngineRole>();
        plugin.SetupGet(p => p.PluginId).Returns("test");
        plugin.SetupGet(p => p.ProviderId).Returns("test");
        plugin.SetupGet(p => p.IsConfigured).Returns(true);
        plugin.SetupGet(p => p.SelectedModelId).Returns("small");
        plugin.SetupGet(p => p.SupportedAccelerationBackends).Returns([]);
        plugin.SetupGet(p => p.TranscriptionModels).Returns([new PluginModelInfo("small", "Small")]);
        using var plugins = TestPluginManagerFactory.Create(transcriptionEngines: [plugin.Object]);
        var settings = TestPluginManagerFactory.CreateSettings(AppSettings.Default);
        using var models = new ModelManagerService(plugins, settings.Object);
        await using var watcher = new WatchFolderService(Path.Join(_tempDir, "data"),
            waitForWorkers: (workers, _) => workers.WaitAsync(TimeSpan.FromMilliseconds(50)));
        await using var services = new ServiceCollection().AddSingleton(watcher).AddSingleton(models).BuildServiceProvider();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.Start(CreateOptions(watch, Path.Join(_tempDir, "output")), async (request, ct) =>
        {
            // ReSharper disable once AccessToDisposedClosure -- finally releases the gate and awaits the worker before disposing models.
            await using var lease = await models.AcquireTranscriptionAsync("plugin:test:small", cancellationToken: ct);
            entered.TrySetResult();
            await release.Task;
            return CreateResult(request);
        });
        var worker = watcher.CurrentRun!.WorkerCompletion;
        Task? shutdown = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            shutdown = App.TearDownAsync(services);
            await shutdown.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(App.SkipProviderDisposal);
            Assert.False(worker.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await watcher.StopAsync();
            await worker.WaitAsync(TimeSpan.FromSeconds(5));
            if (shutdown is not null)
                await shutdown.WaitAsync(TimeSpan.FromSeconds(5));
            App.ResetShutdownDisposalDecisionForTests();
        }
    }

    [Fact]
    public async Task ShutdownCancelsWatchTranscriptionAndLeavesTheFileForRestart()
    {
        var watchPath = Directory.CreateDirectory(Path.Join(_tempDir, "watch")).FullName;
        var outputPath = Directory.CreateDirectory(Path.Join(_tempDir, "output")).FullName;
        var dataPath = Path.Join(_tempDir, "data");
        var source = Path.Join(watchPath, "interrupted.wav");
        File.WriteAllBytes(source, [1, 2, 3]);
        var options = CreateOptions(watchPath, outputPath, deleteSource: true);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var watcher = new WatchFolderService(dataPath))
        {
            await using var services = new ServiceCollection().AddSingleton(watcher).BuildServiceProvider();
            watcher.Start(options, async (request, ct) =>
            {
                entered.TrySetResult(ct);
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return CreateResult(request);
            });

            var token = await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await App.TearDownAsync(services).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(token.IsCancellationRequested);
            Assert.False(watcher.IsRunning);
            Assert.Empty(watcher.History);
            Assert.True(File.Exists(source));
            Assert.Empty(Directory.GetFiles(outputPath));
        }

        await using var restarted = new WatchFolderService(dataPath);
        var completed = Assert.Single(await StartAndWaitForProcessedItemsAsync(restarted, 1, options));
        Assert.True(completed.Success, completed.ErrorMessage);
        Assert.True(File.Exists(Path.Join(outputPath, "interrupted.txt")));
    }

    [Fact]
    public async Task StopAsync_InFlightHandler_AwaitsWorkerBeforeReturning()
    {
        var watchPath = Path.Join(_tempDir, "await-watch");
        var outputPath = Path.Join(_tempDir, "await-output");
        var dataPath = Path.Join(_tempDir, "await-data");
        Directory.CreateDirectory(watchPath);
        Directory.CreateDirectory(outputPath);
        var sourcePath = Path.Join(watchPath, "blocked.wav");
        File.WriteAllBytes(sourcePath, [1, 2, 3]);

        var entered = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var processed = new ConcurrentQueue<WatchFolderHistoryItem>();
        var service = new WatchFolderService(dataPath);
        Task? stopTask = null;
        service.FileProcessed += (_, item) => processed.Enqueue(item);

        try
        {
            service.Start(
                CreateOptions(watchPath, outputPath, deleteSource: true),
                async (request, ct) =>
                {
                    entered.TrySetResult(ct);
                    await release.Task;
                    return CreateResult(request);
                }
            );

            var oldToken = await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            stopTask = service.StopAsync();

            Assert.False(service.IsRunning);
            Assert.Null(service.WatchPath);
            Assert.Null(service.CurrentlyProcessing);
            Assert.True(oldToken.IsCancellationRequested);
            Assert.False(stopTask.IsCompleted);

            release.TrySetResult(true);
            await stopTask.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.True(File.Exists(sourcePath));
            Assert.False(File.Exists(Path.Join(outputPath, "blocked.txt")));
            Assert.Empty(service.History);
            Assert.Empty(processed);
            Assert.False(File.Exists(Path.Join(dataPath, "watch-folder-processed.json")));
        }
        finally
        {
            release.TrySetResult(true);
            if (stopTask is not null)
            {
                await stopTask.WaitAsync(TimeSpan.FromSeconds(15));
            }

            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task Restart_AfterBoundedDrain_UsesFreshRunAndLeavesOldQueuedWorkRetired()
    {
        var oldWatchPath = Path.Join(_tempDir, "restart-old-watch");
        var newWatchPath = Path.Join(_tempDir, "restart-new-watch");
        var outputPath = Path.Join(_tempDir, "restart-output");
        Directory.CreateDirectory(oldWatchPath);
        Directory.CreateDirectory(newWatchPath);
        Directory.CreateDirectory(outputPath);
        File.WriteAllBytes(Path.Join(oldWatchPath, "a-blocked.wav"), [1, 2, 3]);

        var oldEntered = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseOld = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var newEntered = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseNew = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var oldCalls = new ConcurrentQueue<string>();
        var newCalls = new ConcurrentQueue<string>();
        Task? retiredWorkers = null;
        TimeSpan? requestedDeadline = null;
        var retiredWorkersWereIncomplete = false;
        var waitCallCount = 0;

        // ReSharper disable once MoveLocalFunctionAfterJumpStatement -- kept adjacent to the call sites and captured state below.
        Task WaitForWorkers(Task workers, TimeSpan timeout)
        {
            // ReSharper disable once InvertIf -- the first-call special case reads better as the guard.
            if (Interlocked.Increment(ref waitCallCount) == 1)
            {
                retiredWorkers = workers;
                requestedDeadline = timeout;
                retiredWorkersWereIncomplete = !workers.IsCompleted;
                return Task.FromException(new TimeoutException("Simulated worker drain timeout."));
            }

            return workers.WaitAsync(timeout);
        }

        var service = new WatchFolderService(
            Path.Join(_tempDir, "restart-data"),
            WaitForWorkers
        );
        WatchFolderService.WatchFolderRun? oldRun = null;

        try
        {
            service.Start(
                CreateOptions(oldWatchPath, outputPath),
                async (request, ct) =>
                {
                    var fileName = Path.GetFileName(request.FilePath);
                    oldCalls.Enqueue(fileName);
                    // ReSharper disable once InvertIf -- inverting would duplicate the `return CreateResult(request)` tail.
                    if (fileName == "a-blocked.wav")
                    {
                        oldEntered.TrySetResult(ct);
                        await releaseOld.Task;
                    }

                    return CreateResult(request);
                }
            );

            var oldToken = await oldEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            oldRun = service.CurrentRun;
            Assert.NotNull(oldRun);
            var oldPendingFiles = oldRun.PendingFiles;
            var oldQueuedFiles = oldRun.QueuedFiles;
            var oldCancellationSource = oldRun.CancellationSource;
            var oldPendingPath = Path.GetFullPath(
                Path.Join(oldWatchPath, "b-old-pending.wav")
            );
            // Added only now: a file that is ready sooner is transcribed first, whatever its name.
            File.WriteAllBytes(oldPendingPath, [4, 5, 6]);
            Assert.True(
                await Task.Run(() =>
                    SpinWait.SpinUntil(() => oldPendingFiles.Contains(oldPendingPath), TimeSpan.FromSeconds(15))
                )
            );
            Assert.True(oldQueuedFiles.ContainsKey(oldPendingPath));

            await service.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));

            Assert.False(service.IsRunning);
            Assert.True(oldToken.IsCancellationRequested);
            Assert.True(retiredWorkersWereIncomplete);
            Assert.Equal(TimeSpan.FromSeconds(2), requestedDeadline);
            Assert.Same(oldRun.WorkerCompletion, retiredWorkers);
            Assert.False(retiredWorkers!.IsCompleted);
            // The retired-run observer is registered but cannot complete while the old
            // handler is still gated: this fails if the SetRetiredCleanup registration is dropped.
            Assert.False(oldRun.RetiredCleanup.IsCompleted);

            File.WriteAllBytes(Path.Join(newWatchPath, "new.wav"), [7, 8, 9]);
            service.Start(
                CreateOptions(newWatchPath, outputPath),
                async (request, ct) =>
                {
                    newCalls.Enqueue(Path.GetFileName(request.FilePath));
                    newEntered.TrySetResult(ct);
                    await releaseNew.Task;
                    return CreateResult(request);
                }
            );

            var newRun = service.CurrentRun;
            Assert.NotNull(newRun);
            var newToken = await newEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.NotSame(oldRun, newRun);
            Assert.NotSame(oldPendingFiles, newRun.PendingFiles);
            Assert.NotSame(oldQueuedFiles, newRun.QueuedFiles);
            Assert.NotSame(oldCancellationSource, newRun.CancellationSource);
            Assert.NotEqual(oldToken, newToken);
            Assert.True(oldToken.IsCancellationRequested);
            Assert.False(newToken.IsCancellationRequested);

            releaseOld.TrySetResult(true);
            await retiredWorkers.WaitAsync(TimeSpan.FromSeconds(15));
            await oldRun.RetiredCleanup.WaitAsync(TimeSpan.FromSeconds(15));

            // The retired observer disposes the old generation's CTS exactly once when its
            // workers settle; accessing the token afterward must throw.
            Assert.Throws<ObjectDisposedException>(() => _ = oldCancellationSource.Token);
            Assert.Equal(["a-blocked.wav"], oldCalls);
            Assert.Equal(["new.wav"], newCalls);
            Assert.Equal("new.wav", service.CurrentlyProcessing);
            Assert.True(service.OwnsActiveFile(newRun, Path.Join(newWatchPath, "new.wav")));
        }
        finally
        {
            releaseOld.TrySetResult(true);
            releaseNew.TrySetResult(true);
            var finalRun = service.CurrentRun;
            if (service.IsRunning)
            {
                await service.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
            }

            if (retiredWorkers is not null)
            {
                await retiredWorkers.WaitAsync(TimeSpan.FromSeconds(15));
            }

            if (oldRun is not null)
            {
                await oldRun.RetiredCleanup.WaitAsync(TimeSpan.FromSeconds(15));
            }

            if (finalRun is not null && !ReferenceEquals(finalRun, oldRun))
            {
                await finalRun.RetiredCleanup.WaitAsync(TimeSpan.FromSeconds(15));
            }

            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task SameFolderRestart_OldCompletionCannotOverlapOrPublishIntoNewRun()
    {
        var watchPath = Path.Join(_tempDir, "same-watch");
        var outputPath = Path.Join(_tempDir, "same-output");
        var dataPath = Path.Join(_tempDir, "same-data");
        Directory.CreateDirectory(watchPath);
        Directory.CreateDirectory(outputPath);
        var sharedPath = Path.Join(watchPath, "a-shared.wav");
        var newPath = Path.Join(watchPath, "z-new.wav");
        File.WriteAllBytes(sharedPath, [1, 2, 3]);

        var oldEntered = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseOld = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var newEntered = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseNew = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var newProcessed = new TaskCompletionSource<WatchFolderHistoryItem>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var oldCalls = new ConcurrentQueue<string>();
        var newCalls = new ConcurrentQueue<string>();
        var processed = new ConcurrentQueue<WatchFolderHistoryItem>();
        Task? retiredWorkers = null;
        var waitCallCount = 0;

        // ReSharper disable once MoveLocalFunctionAfterJumpStatement -- kept adjacent to the call sites and captured state below.
        Task WaitForWorkers(Task workers, TimeSpan timeout)
        {
            // ReSharper disable once InvertIf -- the first-call special case reads better as the guard.
            if (Interlocked.Increment(ref waitCallCount) == 1)
            {
                retiredWorkers = workers;
                return Task.FromException(new TimeoutException("Simulated worker drain timeout."));
            }

            return workers.WaitAsync(timeout);
        }

        var service = new WatchFolderService(dataPath, WaitForWorkers);
        WatchFolderService.WatchFolderRun? oldRun = null;
        service.FileProcessed += (_, item) =>
        {
            processed.Enqueue(item);
            newProcessed.TrySetResult(item);
        };

        try
        {
            service.Start(
                CreateOptions(watchPath, outputPath, deleteSource: true),
                async (request, ct) =>
                {
                    oldCalls.Enqueue(Path.GetFileName(request.FilePath));
                    oldEntered.TrySetResult(ct);
                    await releaseOld.Task;
                    return CreateResult(request);
                }
            );

            var oldToken = await oldEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            oldRun = service.CurrentRun;
            Assert.NotNull(oldRun);
            Assert.True(service.OwnsActiveFile(oldRun, sharedPath));
            await service.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));

            File.WriteAllBytes(newPath, [4, 5, 6]);
            service.Start(
                CreateOptions(watchPath, outputPath, deleteSource: true),
                async (request, ct) =>
                {
                    newCalls.Enqueue(Path.GetFileName(request.FilePath));
                    newEntered.TrySetResult(ct);
                    await releaseNew.Task;
                    return CreateResult(request);
                }
            );

            var newRun = service.CurrentRun;
            Assert.NotNull(newRun);
            var newToken = await newEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(["a-shared.wav"], oldCalls);
            Assert.Equal(["z-new.wav"], newCalls);
            Assert.DoesNotContain("a-shared.wav", newCalls);
            Assert.NotEqual(oldToken, newToken);
            Assert.True(oldToken.IsCancellationRequested);
            Assert.False(newToken.IsCancellationRequested);
            Assert.True(service.OwnsActiveFile(oldRun, sharedPath));
            Assert.True(service.OwnsActiveFile(newRun, newPath));

            releaseOld.TrySetResult(true);
            await retiredWorkers!.WaitAsync(TimeSpan.FromSeconds(15));
            await oldRun.RetiredCleanup.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.Equal("z-new.wav", service.CurrentlyProcessing);
            Assert.True(service.OwnsActiveFile(newRun, newPath));
            // The retired worker released its own reservation on unwind, so a later rescan of
            // the still-present source is no longer suppressed by a stale reservation.
            Assert.False(service.OwnsActiveFile(oldRun, sharedPath));
            Assert.True(File.Exists(sharedPath));
            Assert.False(File.Exists(Path.Join(outputPath, "a-shared.txt")));
            Assert.Empty(service.History);
            Assert.Empty(processed);
            Assert.Empty(oldRun.FailedFingerprints);
            Assert.False(File.Exists(Path.Join(dataPath, "watch-folder-processed.json")));

            releaseNew.TrySetResult(true);
            var item = await newProcessed.Task.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.True(item.Success, item.ErrorMessage);
            Assert.Equal("z-new.wav", item.FileName);
            Assert.Equal(Path.Join(outputPath, "z-new.txt"), item.OutputPath);
            Assert.True(File.Exists(item.OutputPath));
            Assert.False(File.Exists(newPath));
            Assert.True(File.Exists(sharedPath));
            Assert.Single(service.History);
            Assert.Single(processed);
            await service.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            releaseOld.TrySetResult(true);
            releaseNew.TrySetResult(true);
            var finalRun = service.CurrentRun;
            if (service.IsRunning)
            {
                await service.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
            }

            if (retiredWorkers is not null)
            {
                await retiredWorkers.WaitAsync(TimeSpan.FromSeconds(15));
            }

            if (oldRun is not null)
            {
                await oldRun.RetiredCleanup.WaitAsync(TimeSpan.FromSeconds(15));
            }

            if (finalRun is not null && !ReferenceEquals(finalRun, oldRun))
            {
                await finalRun.RetiredCleanup.WaitAsync(TimeSpan.FromSeconds(15));
            }

            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task DisposeAsync_UsesBoundedStopAndPreventsRestart()
    {
        var watchPath = Path.Join(_tempDir, "dispose-watch");
        var outputPath = Path.Join(_tempDir, "dispose-output");
        Directory.CreateDirectory(watchPath);
        Directory.CreateDirectory(outputPath);
        File.WriteAllBytes(Path.Join(watchPath, "blocked.wav"), [1, 2, 3]);

        var entered = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        Task? retiredWorkers = null;
        TimeSpan? requestedDeadline = null;

        // ReSharper disable once MoveLocalFunctionAfterJumpStatement -- kept adjacent to the call sites and captured state below.
        Task WaitForWorkers(Task workers, TimeSpan timeout)
        {
            retiredWorkers = workers;
            requestedDeadline = timeout;
            return Task.FromException(new TimeoutException("Simulated worker drain timeout."));
        }

        var service = new WatchFolderService(
            Path.Join(_tempDir, "dispose-data"),
            WaitForWorkers
        );
        WatchFolderService.WatchFolderRun? oldRun = null;

        try
        {
            service.Start(
                CreateOptions(watchPath, outputPath),
                async (request, ct) =>
                {
                    entered.TrySetResult(ct);
                    await release.Task;
                    return CreateResult(request);
                }
            );

            var oldToken = await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            oldRun = service.CurrentRun;
            Assert.NotNull(oldRun);
            await service.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));

            Assert.False(service.IsRunning);
            Assert.True(oldToken.IsCancellationRequested);
            Assert.Equal(TimeSpan.FromSeconds(2), requestedDeadline);
            Assert.Same(oldRun.WorkerCompletion, retiredWorkers);
            Assert.Throws<ObjectDisposedException>(
                () => service.Start(CreateOptions(watchPath, outputPath), TranscribeAsync)
            );

            service.Dispose();
            await service.DisposeAsync();
        }
        finally
        {
            release.TrySetResult(true);
            if (retiredWorkers is not null)
            {
                await retiredWorkers.WaitAsync(TimeSpan.FromSeconds(15));
            }

            if (oldRun is not null)
            {
                await oldRun.RetiredCleanup.WaitAsync(TimeSpan.FromSeconds(15));
            }

            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task Start_WhileRecordingIsStillOpen_TranscribesItOnceWhenClosedWithoutHoldingUpOthers()
    {
        var (watchPath, options) = CreateDeletingFolder("open-recording");
        var recordingPath = Path.Join(watchPath, "a-recording.wav");
        await using var service = new WatchFolderService(Path.Join(_tempDir, "open-recording-data"));
        var heard = new HeardFiles(service);

        // A separate program, because .NET locks the files it writes and most recorders don't.
        var startInfo = new ProcessStartInfo("sh") { RedirectStandardInput = true };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("exec cat > \"$1\"");
        startInfo.ArgumentList.Add("sh");
        startInfo.ArgumentList.Add(recordingPath);
        using var recorder = Process.Start(startInfo)!;
        await using (var recording = recorder.StandardInput.BaseStream)
        {
            await recording.WriteAsync(new byte[] { 1, 2, 3 });
            await recording.FlushAsync();
            File.WriteAllBytes(Path.Join(watchPath, "b-finished.wav"), [1]);
            service.Start(options, heard.HearAsync);

            await heard.WaitForProcessedAsync(1);
            await Task.Delay(1000);
            Assert.Equal([("b-finished.wav", 1L)], heard.Files);

            await recording.WriteAsync(new byte[] { 4, 5, 6 });
        }

        await recorder.WaitForExitAsync();
        await heard.WaitForProcessedAsync(2);

        Assert.Equal([("b-finished.wav", 1L), ("a-recording.wav", 6L)], heard.Files);
        Assert.All(service.History, item => Assert.True(item.Success, item.ErrorMessage));
        Assert.Empty(Directory.EnumerateFiles(watchPath));
    }

    [Fact]
    public async Task Start_WhenWriterKeepsReopeningTheFile_TranscribesItOnce()
    {
        var (watchPath, options) = CreateDeletingFolder("reopened");
        var path = Path.Join(watchPath, "copy.wav");
        File.WriteAllBytes(path, [1]);
        // Well over the two passes the service needs to see a change and check the file again.
        var quietTime = TimeSpan.FromSeconds(2);
        var writes = 0;
        var writtenAt = 0L;
        var waits = new ConcurrentQueue<TimeSpan>();
        await using var service = new WatchFolderService(Path.Join(_tempDir, "reopened-data"))
        {
            QuietTime = quietTime,
            CheckWriters = CheckWriters,
        };
        var heard = new HeardFiles(service);
        service.Start(options, heard.HearAsync);

        await heard.WaitForProcessedAsync(1);

        Assert.Equal([("copy.wav", 3L)], heard.Files);
        Assert.All(waits, wait => Assert.True(wait >= quietTime, $"{wait}"));
        Assert.Empty(Directory.EnumerateFiles(watchPath));
        return;

        // Writing from here, not on a timer, always lands before the service calls the file complete.
        WatchFolderWriterCheck CheckWriters(string checkedPath)
        {
            if (writes > 0)
            {
                waits.Enqueue(Stopwatch.GetElapsedTime(writtenAt));
            }

            // ReSharper disable once InvertIf -- both paths end in the same check.
            if (writes < 2)
            {
                using (var stream = new FileStream(path, FileMode.Append))
                {
                    stream.WriteByte(1);
                }

                writes++;
                writtenAt = Stopwatch.GetTimestamp();
            }

            return WatchFolderSourceFile.CheckWriters(checkedPath);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessFile_WhenSourceIsReplacedDuringTranscription_KeepsAndTranscribesTheNewOne(
        bool byRename
    )
    {
        var (watchPath, options) = CreateDeletingFolder("replaced");
        var path = Path.Join(watchPath, "voice.wav");
        File.WriteAllBytes(path, [1]);
        await using var service = new WatchFolderService(Path.Join(_tempDir, "replaced-data"));
        var heard = new HeardFiles(service);
        service.Start(
            options,
            (request, ct) =>
            {
                var result = heard.HearAsync(request, ct);
                if (heard.Files.Count > 1)
                {
                    return result;
                }

                if (byRename)
                {
                    var stagedPath = Path.Join(_tempDir, "staged.wav");
                    File.WriteAllBytes(stagedPath, [1, 2]);
                    File.Move(stagedPath, path, overwrite: true);
                }
                else
                {
                    File.WriteAllBytes(path, [1, 2]);
                }

                return result;
            }
        );

        await heard.WaitForProcessedAsync(2);

        Assert.Equal([("voice.wav", 1L), ("voice.wav", 2L)], heard.Files);
        Assert.True(service.History[1].ShowsWarning);
        Assert.Null(service.History[0].ErrorMessage);
        Assert.Empty(Directory.EnumerateFiles(watchPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessFile_WhenReplacementHasSameSizeAndTime_KeepsIt(bool byRename)
    {
        var (watchPath, options) = CreateDeletingFolder("lookalike");
        var path = Path.Join(watchPath, "voice.wav");
        File.WriteAllBytes(path, [1]);
        await using var service = new WatchFolderService(Path.Join(_tempDir, "lookalike-data"));
        var heard = new HeardFiles(service);
        service.Start(
            options,
            (request, ct) =>
            {
                var time = File.GetLastWriteTimeUtc(path);
                var newPath = byRename ? Path.Join(_tempDir, "lookalike.wav") : path;
                File.WriteAllBytes(newPath, [2]);
                File.SetLastWriteTimeUtc(newPath, time);
                File.Move(newPath, path, overwrite: true);
                return heard.HearAsync(request, ct);
            }
        );

        await heard.WaitForProcessedAsync(1);

        Assert.True(Assert.Single(service.History).ShowsWarning);
        Assert.Equal([2], File.ReadAllBytes(path));
        Assert.Single(Directory.EnumerateFiles(watchPath));
    }

    [Fact]
    public void TryDelete_WhenNameIsTakenOverTwice_KeepsBothFiles()
    {
        var path = Path.Join(_tempDir, "voice.wav");
        var secondPath = Path.Join(_tempDir, "second.tmp");
        File.WriteAllBytes(path, [1]);
        File.WriteAllBytes(secondPath, [2]);
        var status = WatchFolderSourceFile.CheckWriters(path).Status!.Value;

        var deleted = WatchFolderSourceFile.TryDelete(
            path,
            status,
            currentPath =>
            {
                if (currentPath == path)
                {
                    File.Move(secondPath, path, overwrite: true);
                }
                else
                {
                    File.WriteAllBytes(path, [3]);
                }
            }
        );

        Assert.False(deleted);
        Assert.Equal([3], File.ReadAllBytes(path));
        Assert.Equal([2], File.ReadAllBytes(Path.Join(_tempDir, "voice (1).wav")));
        Assert.Equal(2, Directory.EnumerateFiles(_tempDir).Count());
    }

    [Fact]
    public async Task TryDelete_WhenAProgramOpensTheFileMeanwhile_RestoresItForThatProgram()
    {
        var path = Path.Join(_tempDir, "voice.wav");
        File.WriteAllBytes(path, [1]);
        var status = WatchFolderSourceFile.CheckWriters(path).Status!.Value;
        Task? writer = null;

        var deleted = WatchFolderSourceFile.TryDelete(
            path,
            status,
            currentPath =>
            {
                if (currentPath != path)
                {
                    return;
                }

                // Opening waits for the lease to be released.
                writer = Task.Run(() =>
                {
                    using var stream = new FileStream(path, FileMode.Append);
                    stream.WriteByte(2);
                });
                Assert.True(
                    SpinWait.SpinUntil(
                        () => IsLeaseBreaking(status.Inode),
                        TimeSpan.FromSeconds(15)
                    )
                );
            }
        );
        await writer!.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.False(deleted);
        Assert.Equal([1, 2], File.ReadAllBytes(path));
        Assert.Single(Directory.EnumerateFiles(_tempDir));
        return;

        // The kernel lists the lease this way once a program is waiting to open the file.
        static bool IsLeaseBreaking(ulong inode)
        {
            return File.ReadLines("/proc/locks")
                .Any(line => line.Contains("BREAKING") && line.Contains($":{inode} "));
        }
    }

    [Fact]
    public async Task ProcessQueue_WhenThePassIsDelayed_StartsTheQuietTimeWhenTheChangeIsSeen()
    {
        var (watchPath, options) = CreateDeletingFolder("delayed-pass");
        var firstPath = Path.Join(watchPath, "a.wav");
        var secondPath = Path.Join(watchPath, "b.wav");
        File.WriteAllBytes(firstPath, [1]);
        File.WriteAllBytes(secondPath, [1]);
        var quietTime = TimeSpan.FromSeconds(1);
        var seenAt = 0L;
        var openName = "";
        var waits = new ConcurrentDictionary<string, TimeSpan>();
        await using var service = new WatchFolderService(Path.Join(_tempDir, "delayed-pass-data"))
        {
            QuietTime = quietTime,
            CheckWriters = CheckWriters,
        };
        var heard = new HeardFiles(service);
        service.Start(options, heard.HearAsync);

        await heard.WaitForProcessedAsync(2);

        Assert.Equal(1L, heard.Files.Single(file => file.Name == openName).Length);
        Assert.Equal(2L, heard.Files.Single(file => file.Name != openName).Length);
        Assert.Equal(2, waits.Count);
        Assert.All(waits, wait => Assert.True(wait.Value >= quietTime, $"{wait}"));
        return;

        WatchFolderWriterCheck CheckWriters(string path)
        {
            if (seenAt == 0)
            {
                // Longer than the quiet time, so a reset to the start of the pass is already over.
                Thread.Sleep(quietTime * 2);
                // The worker can start during the scan and requeue the first file behind the second.
                openName = Path.GetFileName(path);
                File.WriteAllBytes(path == firstPath ? secondPath : firstPath, [1, 2]);
                seenAt = Stopwatch.GetTimestamp();
                return new WatchFolderWriterCheck(WatchFolderWriterState.Writing, null);
            }

            waits.TryAdd(Path.GetFileName(path), Stopwatch.GetElapsedTime(seenAt));
            return WatchFolderSourceFile.CheckWriters(path);
        }
    }

    [Fact]
    public async Task ProcessFile_WhenWritersCannotBeSeen_WaitsLongerAndKeepsTheSource()
    {
        var (watchPath, options) = CreateDeletingFolder("unknown-writer");
        var path = Path.Join(watchPath, "voice.wav");
        File.WriteAllBytes(path, [1]);
        var unknownWriterQuietTime = TimeSpan.FromSeconds(3);
        var quietSince = 0L;
        var waited = TimeSpan.Zero;
        await using var service = new WatchFolderService(Path.Join(_tempDir, "unknown-writer-data"))
        {
            QuietTime = TimeSpan.Zero,
            UnknownWriterQuietTime = unknownWriterQuietTime,
            CheckWriters = CheckWriters,
        };
        var heard = new HeardFiles(service);
        service.Start(
            options,
            (request, ct) =>
            {
                waited = Stopwatch.GetElapsedTime(quietSince);
                return heard.HearAsync(request, ct);
            }
        );

        await heard.WaitForProcessedAsync(1);

        Assert.True(waited >= unknownWriterQuietTime, $"Transcribed after {waited}.");
        Assert.True(Assert.Single(service.History).ShowsWarning);
        Assert.True(File.Exists(path));
        return;

        WatchFolderWriterCheck CheckWriters(string _)
        {
            if (quietSince != 0)
            {
                return new WatchFolderWriterCheck(WatchFolderWriterState.Unknown, null);
            }

            // Restarts the quiet time, so a late worker start isn't counted as waiting.
            quietSince = Stopwatch.GetTimestamp();
            return new WatchFolderWriterCheck(WatchFolderWriterState.Writing, null);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessFile_WhenFileChangesWhileWaitingForTheEngine_TranscribesOnlyTheFinalOne(
        bool sameSizeAndTime
    )
    {
        var (watchPath, options) = CreateDeletingFolder("changed-in-backoff");
        var path = Path.Join(watchPath, "voice.wav");
        File.WriteAllBytes(path, [1]);
        var time = File.GetLastWriteTimeUtc(path);
        var changedAt = 0L;
        var quietTime = TimeSpan.Zero;
        await using var service = new WatchFolderService(
            Path.Join(_tempDir, "changed-in-backoff-data"),
            readinessRetryDelay: async (_, ct) =>
            {
                await File.WriteAllBytesAsync(path, sameSizeAndTime ? [2] : [1, 2], ct);
                if (sameSizeAndTime)
                {
                    File.SetLastWriteTimeUtc(path, time);
                }

                changedAt = Stopwatch.GetTimestamp();
            }
        );
        var heard = new HeardFiles(service);
        var attempts = 0;
        service.Start(
            options,
            (request, ct) =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    throw new WatchFolderNotReadyException("The engine is loading.");
                }

                quietTime = Stopwatch.GetElapsedTime(changedAt);
                return heard.HearAsync(request, ct);
            }
        );

        await heard.WaitForProcessedAsync(1);

        Assert.Equal([("voice.wav", sameSizeAndTime ? 1L : 2L)], heard.Files);
        Assert.Null(Assert.Single(service.History).ErrorMessage);
        Assert.True(quietTime >= service.QuietTime, $"Transcribed {quietTime} after the change.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessFile_WhenFileChangesDuringTheStateNotification_TranscribesOnlyTheFinalOne(
        bool staysOpen
    )
    {
        var watchPath = Path.Join(_tempDir, "changed-in-notification-watch");
        var dataPath = Path.Join(_tempDir, "changed-in-notification-data");
        Directory.CreateDirectory(watchPath);
        var path = Path.Join(watchPath, "voice.wav");
        File.WriteAllBytes(path, [1]);
        await using var service = new WatchFolderService(dataPath);
        var heard = new HeardFiles(service);
        var writer = new TaskCompletionSource<FileStream>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        service.StateChanged += (_, _) =>
        {
            // ReSharper disable once AccessToDisposedClosure -- DisposeAsync drains the worker that raises this.
            if (service.CurrentlyProcessing is null || writer.Task.IsCompleted)
            {
                return;
            }

            var stream = new FileStream(path, FileMode.Append);
            if (!staysOpen)
            {
                using (stream)
                {
                    stream.WriteByte(2);
                }
            }

            writer.SetResult(stream);
        };
        service.Start(
            CreateOptions(watchPath, Path.Join(_tempDir, "changed-in-notification-output")),
            heard.HearAsync
        );

        await using (var stream = await writer.Task.WaitAsync(TimeSpan.FromSeconds(15)))
        {
            if (staysOpen)
            {
                await Task.Delay(1000);
                Assert.Empty(heard.Files);
                stream.WriteByte(2);
            }
        }

        await heard.WaitForProcessedAsync(1);

        Assert.Equal([("voice.wav", 2L)], heard.Files);
        Assert.Null(Assert.Single(service.History).ErrorMessage);
        Assert.Equal(
            [CreateTestFingerprint(path)],
            ReadFingerprints(Path.Join(dataPath, "watch-folder-processed.json"))
        );
    }

    private (string WatchPath, WatchFolderOptions Options) CreateDeletingFolder(string name)
    {
        var watchPath = Path.Join(_tempDir, $"{name}-watch");
        Directory.CreateDirectory(watchPath);
        return (
            watchPath,
            CreateOptions(watchPath, Path.Join(_tempDir, $"{name}-output"), deleteSource: true)
        );
    }

    /// <summary>Records the size of every file the engine was given.</summary>
    private sealed class HeardFiles
    {
        private readonly SemaphoreSlim _processed = new(0);
        private int _awaited;

        public HeardFiles(WatchFolderService service)
        {
            service.FileProcessed += (_, _) => _processed.Release();
        }

        public ConcurrentQueue<(string Name, long Length)> Files { get; } = new();

        public Task<WatchFolderTranscriptionResult> HearAsync(
            WatchFolderTranscriptionRequest request,
            CancellationToken ct
        )
        {
            ct.ThrowIfCancellationRequested();
            Files.Enqueue(
                (Path.GetFileName(request.FilePath), new FileInfo(request.FilePath).Length)
            );
            return Task.FromResult(CreateResult(request));
        }

        public async Task WaitForProcessedAsync(int total)
        {
            for (; _awaited < total; _awaited++)
            {
                Assert.True(await _processed.WaitAsync(TimeSpan.FromSeconds(15)));
            }
        }
    }

    private static async Task<IReadOnlyList<WatchFolderHistoryItem>>
        StartAndWaitForProcessedItemsAsync(
            WatchFolderService service,
            int expectedCount,
            WatchFolderOptions options,
            Func<
                WatchFolderTranscriptionRequest,
                CancellationToken,
                Task<WatchFolderTranscriptionResult>
            >? transcribe = null
        )
    {
        var completion = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var items = new ConcurrentQueue<WatchFolderHistoryItem>();

        void OnFileProcessed(object? sender, WatchFolderHistoryItem item)
        {
            items.Enqueue(item);
            if (items.Count >= expectedCount)
            {
                completion.TrySetResult(true);
            }
        }

        service.FileProcessed += OnFileProcessed;
        try
        {
            service.Start(options, transcribe ?? TranscribeAsync);
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(15));
            return items.ToList();
        }
        finally
        {
            service.FileProcessed -= OnFileProcessed;
        }
    }

    private static Task<WatchFolderTranscriptionResult> TranscribeAsync(
        WatchFolderTranscriptionRequest request,
        CancellationToken ct
    )
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(CreateResult(request));
    }

    private static WatchFolderOptions CreateOptions(
        string watchPath,
        string outputPath,
        bool deleteSource = false
    )
    {
        return new WatchFolderOptions(
            watchPath,
            outputPath,
            WatchFolderOutputFormat.PlainText,
            deleteSource
        );
    }

    private static WatchFolderTranscriptionResult CreateResult(
        WatchFolderTranscriptionRequest request
    )
    {
        return new WatchFolderTranscriptionResult(
            $"Transcribed {Path.GetFileName(request.FilePath)}",
            "en",
            1,
            0.1,
            [],
            "fake",
            "test"
        );
    }

    private static string CreateTestFingerprint(string path)
    {
        var info = new FileInfo(path);
        return $"{Path.GetFullPath(path)}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
    }

    private static HashSet<string> ReadFingerprints(string path)
    {
        return JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(path))
               ?? throw new JsonException("Fingerprint test fixture contained JSON null.");
    }
}
