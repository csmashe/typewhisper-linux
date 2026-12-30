using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using TypeWhisper.Core;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services.Localization;

namespace TypeWhisper.Linux.Services;

internal sealed class WatchFolderNotReadyException : Exception
{
    public WatchFolderNotReadyException(string message)
        : base(message)
    {
    }
}

public sealed class WatchFolderService : IDisposable, IAsyncDisposable
{
    private const int MaxExportPathAttempts = 1000;
    internal const int ReadinessRetryAttemptLimit = 3;
    private static readonly TimeSpan s_readinessRetryBaseDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan s_workerDrainDeadline = TimeSpan.FromSeconds(2);

    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true,
    };

    private readonly ConcurrentDictionary<string, WatchFolderRun> _activeFiles = new(
        StringComparer.Ordinal
    );

    private readonly AtomicJsonStore<ImmutableArray<WatchFolderHistoryItem>> _historyStore;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly Func<TimeSpan, CancellationToken, Task> _readinessRetryDelay;
    private readonly AtomicJsonStore<ImmutableHashSet<string>> _processedFingerprintsStore;
    private readonly Lock _stateGate = new();
    private readonly Func<Task, TimeSpan, Task> _waitForWorkers;
    private volatile WatchFolderRun? _currentRun;
    private WatchFolderRun? _currentlyProcessingRun;
    private string? _currentlyProcessing;
    private bool _disposed;
    private string? _watchPath;

    public WatchFolderService()
        : this(TypeWhisperEnvironment.DataPath)
    {
    }

    internal WatchFolderService(string dataPath)
        : this(
            dataPath,
            static (workers, timeout) => workers.WaitAsync(timeout),
            AtomicFileWrite.WriteAllText,
            static (delay, ct) => Task.Delay(delay, ct)
        )
    {
    }

    internal WatchFolderService(
        string dataPath,
        Func<TimeSpan, CancellationToken, Task> readinessRetryDelay
    )
        : this(
            dataPath,
            static (workers, timeout) => workers.WaitAsync(timeout),
            AtomicFileWrite.WriteAllText,
            readinessRetryDelay
        )
    {
    }

    internal WatchFolderService(
        string dataPath,
        Func<Task, TimeSpan, Task> waitForWorkers
    )
        : this(
            dataPath,
            waitForWorkers,
            AtomicFileWrite.WriteAllText,
            static (delay, ct) => Task.Delay(delay, ct)
        )
    {
    }

    internal WatchFolderService(
        string dataPath,
        Func<Task, TimeSpan, Task> waitForWorkers,
        Action<string, string> atomicWriteAllText
    )
        : this(
            dataPath,
            waitForWorkers,
            atomicWriteAllText,
            static (delay, ct) => Task.Delay(delay, ct)
        )
    {
    }

    private WatchFolderService(
        string dataPath,
        Func<Task, TimeSpan, Task> waitForWorkers,
        Action<string, string> atomicWriteAllText,
        Func<TimeSpan, CancellationToken, Task> readinessRetryDelay
    )
    {
        _waitForWorkers = waitForWorkers;
        _readinessRetryDelay = readinessRetryDelay;
        Directory.CreateDirectory(dataPath);
        var processedFingerprintsPath = Path.Join(
            dataPath,
            "watch-folder-processed.json"
        );
        _processedFingerprintsStore = new AtomicJsonStore<ImmutableHashSet<string>>(
            processedFingerprintsPath,
            static () => ImmutableHashSet.Create<string>(StringComparer.Ordinal),
            new AtomicJsonStoreOptions<ImmutableHashSet<string>>
            {
                JsonOptions = s_jsonOptions,
                BackupMode = AtomicJsonBackupMode.LastKnownGood,
                CorruptFilePolicy = AtomicJsonCorruptFilePolicy.PreserveAndReset,
                Deserialize = json =>
                    (
                        JsonSerializer.Deserialize<HashSet<string>>(json, s_jsonOptions)
                        ?? throw new JsonException(
                            "Watch folder fingerprint generation contained JSON null."
                        )
                    ).ToImmutableHashSet(StringComparer.Ordinal),
                Diagnostic = diagnostic =>
                    Debug.WriteLine(
                        $"Watch folder fingerprints {diagnostic.Kind} at "
                        + $"'{diagnostic.Path}'."
                    ),
            },
            atomicWriteAllText
        );
        _historyStore = new AtomicJsonStore<ImmutableArray<WatchFolderHistoryItem>>(
            Path.Join(dataPath, "watch-folder-history.json"),
            static () => [],
            new AtomicJsonStoreOptions<ImmutableArray<WatchFolderHistoryItem>>
            {
                JsonOptions = s_jsonOptions,
                CorruptFilePolicy = AtomicJsonCorruptFilePolicy.PreserveAndReset,
                Deserialize = json =>
                {
                    var history =
                        JsonSerializer.Deserialize<
                            ImmutableArray<WatchFolderHistoryItem>
                        >(json, s_jsonOptions);
                    return history.IsDefault
                        ? throw new JsonException(
                            "Watch folder history contained JSON null."
                        )
                        : [.. history.Take(100)];
                },
            },
            atomicWriteAllText
        );
        // Settle corrupt-file recovery now, but neither file is essential: the pre-store loaders
        // both degraded to empty rather than failing construction.
        _ = ReadProcessedFingerprints();
        _ = ReadHistory();
    }

    // ReSharper disable once UnusedAutoPropertyAccessor.Global  public service-state accessor exposing the active watch path (parallels CurrentlyProcessing/IsRunning)
    public string? WatchPath
    {
        get
        {
            lock (_stateGate)
            {
                return _watchPath;
            }
        }
    }

    public string? CurrentlyProcessing
    {
        get
        {
            lock (_stateGate)
            {
                return _currentlyProcessing;
            }
        }
    }

    public bool IsRunning
    {
        get
        {
            var run = _currentRun;
            return run is not null
                   && run.WorkerFailure is null
                   && !run.CancellationSource.IsCancellationRequested;
        }
    }

    internal WatchFolderRun? CurrentRun => _currentRun;

    /// <summary>How long a file must go unwritten before it counts as complete.</summary>
    internal TimeSpan QuietTime { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>The same when writers can't be seen, such as on a network drive.</summary>
    internal TimeSpan UnknownWriterQuietTime { get; init; } = TimeSpan.FromSeconds(30);

    internal Func<string, WatchFolderWriterCheck> CheckWriters { get; init; } =
        WatchFolderSourceFile.CheckWriters;

    public IReadOnlyList<WatchFolderHistoryItem> History => ReadHistory().ToArray();

    public void Dispose()
    {
        DisposeAsync().AsTask().ConfigureAwait(false).GetAwaiter().GetResult();
    }

    public ValueTask DisposeAsync()
    {
        return new ValueTask(DisposeAsyncCore());
    }

    public void Start(
        WatchFolderOptions options,
        Func<
            WatchFolderTranscriptionRequest,
            CancellationToken,
            Task<WatchFolderTranscriptionResult>
        > transcribeHandler
    )
    {
        _lifecycleGate.Wait();
        try
        {
            ThrowIfDisposed();
            StopCoreAsync().ConfigureAwait(false).GetAwaiter().GetResult();

            if (string.IsNullOrWhiteSpace(options.WatchPath))
            {
                throw new ArgumentException("Watch folder path is required.", nameof(options));
            }

            Directory.CreateDirectory(options.WatchPath);
            if (!string.IsNullOrWhiteSpace(options.OutputPath))
            {
                Directory.CreateDirectory(options.OutputPath);
            }

            StartRun(options, transcribeHandler);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public void Stop()
    {
        StopAsync().ConfigureAwait(false).GetAwaiter().GetResult();
    }

    // Retired workers keep their file reservation until the handler releases its model lease.
    // Closing the service prevents a new run between this check and model disposal.
    internal async Task<bool> QuiesceAsync()
    {
        await DisposeAsync().ConfigureAwait(false);
        return _activeFiles.IsEmpty;
    }

    public async Task StopAsync()
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public void ClearHistory()
    {
        var changed = false;
        try
        {
            _historyStore.Update(
                current =>
                {
                    changed = !current.IsEmpty;
                    return changed ? [] : current;
                }
            );
        }
        catch (Exception ex) when (IsExpectedPersistenceException(ex))
        {
            Debug.WriteLine($"Failed to clear watch folder history: {ex}");
            return;
        }

        if (changed)
        {
            OnStateChanged();
        }
    }

    public event EventHandler? StateChanged;
    // ReSharper disable once EventNeverSubscribedTo.Global -- public API; raised for each processed file for external/future subscribers.
    public event EventHandler<WatchFolderHistoryItem>? FileProcessed;

    private void StartRun(
        WatchFolderOptions options,
        Func<
            WatchFolderTranscriptionRequest,
            CancellationToken,
            Task<WatchFolderTranscriptionResult>
        > transcribeHandler
    )
    {
        var cancellationSource = new CancellationTokenSource();
        FileSystemWatcher? watcher = null;
        WatchFolderRun run;
        try
        {
            watcher = new FileSystemWatcher(options.WatchPath)
            {
                NotifyFilter =
                    NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.Attributes,
                IncludeSubdirectories = false,
            };
            run = new WatchFolderRun(
                cancellationSource,
                options,
                transcribeHandler,
                watcher
            );
            watcher.Created += (_, e) => TryScanEventFolder(run, e.FullPath);
            watcher.Changed += (_, e) => TryScanEventFolder(run, e.FullPath);
            watcher.Deleted += (_, e) => run.ForgetDenial(e.FullPath);
            watcher.Renamed += (_, e) =>
            {
                run.ForgetDenial(e.OldFullPath);
                TryScanEventFolder(run, e.FullPath);
            };
            watcher.EnableRaisingEvents = true;
        }
        catch
        {
            watcher?.Dispose();
            cancellationSource.Dispose();
            throw;
        }

        // ReSharper disable once MethodSupportsCancellation -- the worker observes run.CancellationSource internally; passing the token to Task.Run would leave a Canceled task for StopCoreAsync to await.
        var queueWorker = Task.Run(() => ProcessQueueAsync(run));
        var observedQueueWorker = ObserveWorkerAsync(run, queueWorker, "queue");
        // Periodic rescan catches files missed when the OS event buffer overflows.
        // ReSharper disable once MethodSupportsCancellation -- the worker observes run.CancellationSource internally; passing the token to Task.Run would leave a Canceled task for StopCoreAsync to await.
        var rescanWorker = Task.Run(() => RescanLoopAsync(run));
        var observedRescanWorker = ObserveWorkerAsync(run, rescanWorker, "rescan");
        run.SetWorkers(observedQueueWorker, observedRescanWorker);

        lock (_stateGate)
        {
            _watchPath = options.WatchPath;
            _currentlyProcessing = null;
            _currentlyProcessingRun = null;
            _currentRun = run;
        }

        ScanFolder(run, options.WatchPath);
        OnStateChanged();
    }

    private async Task StopCoreAsync()
    {
        WatchFolderRun? run;
        lock (_stateGate)
        {
            run = _currentRun;
            _currentRun = null;
        }

        if (run is not null)
        {
            try
            {
                run.Watcher.EnableRaisingEvents = false;
            }
            catch (ObjectDisposedException)
            {
                // A concurrent watcher callback can observe disposal while retiring the run.
            }

            run.Watcher.Dispose();
            try
            {
                // ReSharper disable once MethodHasAsyncOverload -- CancelAsync would add a yield point between watcher teardown and worker cancellation that a concurrent Start could interleave with.
                run.CancellationSource.Cancel();
            }
            catch (AggregateException ex)
            {
                Debug.WriteLine($"WatchFolder cancellation callback failed: {ex}");
            }
        }

        lock (_stateGate)
        {
            _watchPath = null;
            if (run is null || ReferenceEquals(_currentlyProcessingRun, run))
            {
                _currentlyProcessing = null;
                _currentlyProcessingRun = null;
            }
        }

        OnStateChanged();
        if (run is null)
        {
            return;
        }

        var timedOut = false;
        try
        {
            await _waitForWorkers(run.WorkerCompletion, s_workerDrainDeadline)
                .ConfigureAwait(false);
        }
        catch (TimeoutException) when (!run.WorkerCompletion.IsCompleted)
        {
            timedOut = true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"WatchFolder worker stopped with an error: {ex}");
        }

        if (timedOut)
        {
            run.SetRetiredCleanup(ObserveRetiredRunAsync(run));
            return;
        }

        run.DisposeCancellationSource();
    }

    private static async Task ObserveRetiredRunAsync(WatchFolderRun run)
    {
        try
        {
            await run.WorkerCompletion.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Retired WatchFolder worker stopped with an error: {ex}");
        }
        finally
        {
            run.DisposeCancellationSource();
        }
    }

    private async Task DisposeAsyncCore()
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private void TryScanEventFolder(WatchFolderRun run, string filePath)
    {
        if (!IsRunCurrentAndLive(run))
        {
            return;
        }

        try
        {
            var folderPath = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(folderPath))
            {
                ScanFolder(run, folderPath);
            }
        }
        catch (Exception ex) when (IsExpectedFolderScanException(ex))
        {
            Debug.WriteLine($"WatchFolder event scan failed: {ex}");
        }
    }

    private void ScanFolder(WatchFolderRun run, string folderPath)
    {
        if (!IsRunCurrentAndLive(run) || !Directory.Exists(folderPath))
        {
            return;
        }

        try
        {
            // ReSharper disable once DefaultStringComparerUsage -- the order users see in their file manager.
            foreach (
                var filePath in Directory
                    .EnumerateFiles(folderPath)
                    .Where(AudioFileService.IsSupported)
                    .OrderBy(Path.GetFileName)
            )
            {
                if (!IsRunCurrentAndLive(run))
                {
                    return;
                }

                EnqueueFile(run, filePath);
            }
        }
        catch (Exception ex) when (IsExpectedFolderScanException(ex))
        {
            Debug.WriteLine($"WatchFolder scan failed: {ex}");
        }
    }

    private void EnqueueFile(WatchFolderRun run, string filePath)
    {
        if (!IsRunCurrentAndLive(run))
        {
            return;
        }

        var fullPath = Path.GetFullPath(filePath);
        if (_activeFiles.ContainsKey(fullPath))
        {
            return;
        }

        if (
            WatchFolderFileVersion.TryRead(fullPath) is not { } version
            || IsKnownFingerprint(run, CreateFingerprint(fullPath, version))
        )
        {
            return;
        }

        // The quiet time starts here, so it also runs while another file is being transcribed.
        if (!run.QueuedFiles.TryAdd(fullPath, new PendingFile(version, Stopwatch.GetTimestamp())))
        {
            return;
        }

        if (!IsRunCurrentAndLive(run))
        {
            run.QueuedFiles.TryRemove(fullPath, out _);
            return;
        }

        run.PendingFiles.Enqueue(fullPath);
    }

    private async Task ProcessQueueAsync(WatchFolderRun run)
    {
        var ct = run.CancellationSource.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                // A file that isn't complete goes to the back, so it doesn't hold up the others.
                // One timestamp per pass keeps files that arrived together in order.
                var now = Stopwatch.GetTimestamp();
                for (
                    var remaining = run.PendingFiles.Count;
                    remaining > 0 && run.PendingFiles.TryDequeue(out var filePath);
                    remaining--
                )
                {
                    ct.ThrowIfCancellationRequested();
                    if (!IsCompleteOrGone(run, filePath, now, out var completeFile))
                    {
                        run.PendingFiles.Enqueue(filePath);
                        continue;
                    }

                    run.QueuedFiles.TryRemove(filePath, out _);
                    if (completeFile is null)
                    {
                        continue;
                    }

                    await ProcessFileAsync(run, filePath, completeFile.Value, ct);
                    now = Stopwatch.GetTimestamp();
                }

                await Task.Delay(500, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopped.
        }
    }

    /// <summary>
    ///     Returns <see langword="false" /> while the file may still be being written.
    ///     <paramref name="completeFile" /> is set only when the file is complete.
    /// </summary>
    private bool IsCompleteOrGone(
        WatchFolderRun run,
        string filePath,
        long now,
        out CompleteFile? completeFile
    )
    {
        completeFile = null;
        if (WatchFolderFileVersion.TryRead(filePath) is not { } current)
        {
            return true;
        }

        if (!run.QueuedFiles.TryGetValue(filePath, out var pending) || pending.Version != current)
        {
            run.QueuedFiles[filePath] = new PendingFile(current, Stopwatch.GetTimestamp());
            return false;
        }

        var quietTime = Stopwatch.GetElapsedTime(pending.QuietSince, now);
        if (quietTime < QuietTime)
        {
            return false;
        }

        if (ReadAccessDenied(filePath))
        {
            // Not marked as failed: a permission change keeps the fingerprint, and the file is queued again.
            ReportDeniedSource(run, filePath);
            return true;
        }

        run.ForgetDenial(filePath);

        var writers = CheckWriters(filePath);
        if (writers.State is WatchFolderWriterState.Writing)
        {
            run.QueuedFiles[filePath] = pending with { QuietSince = Stopwatch.GetTimestamp() };
            return false;
        }

        if (
            (writers.State is WatchFolderWriterState.Unknown && quietTime < UnknownWriterQuietTime)
            // Read again: a writer may have finished between the first reading and the check.
            || WatchFolderFileVersion.TryRead(filePath) != current
        )
        {
            return false;
        }

        completeFile = new CompleteFile(current, writers.Status);
        return true;
    }

    private async Task ObserveWorkerAsync(WatchFolderRun run, Task worker, string workerName)
    {
        try
        {
            await worker.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"WatchFolder {workerName} worker stopped with an error: {ex}");
            if (run.CancellationSource.IsCancellationRequested)
            {
                return;
            }

            MarkQueueWorkerFailed(run, ex);
            return;
        }

        if (!run.CancellationSource.IsCancellationRequested)
        {
            MarkQueueWorkerFailed(
                run,
                new InvalidOperationException(
                    $"Watch-folder {workerName} worker stopped unexpectedly."
                )
            );
        }
    }

    private void MarkQueueWorkerFailed(WatchFolderRun run, Exception failure)
    {
        if (!run.TrySetWorkerFailure(failure))
        {
            return;
        }

        try
        {
            run.CancellationSource.Cancel();
        }
        catch (AggregateException ex)
        {
            Debug.WriteLine($"WatchFolder cancellation callback failed: {ex}");
        }

        // Release the watcher so a failed run does not leak its inotify handle or keep firing
        // event callbacks while the service reports itself stopped.
        try
        {
            run.Watcher.EnableRaisingEvents = false;
        }
        catch (ObjectDisposedException)
        {
            // A concurrent Stop can dispose the watcher while the failure is being recorded.
        }

        run.Watcher.Dispose();

        var isCurrent = false;
        lock (_stateGate)
        {
            if (ReferenceEquals(_currentRun, run))
            {
                _watchPath = null;
                if (ReferenceEquals(_currentlyProcessingRun, run))
                {
                    _currentlyProcessing = null;
                    _currentlyProcessingRun = null;
                }

                isCurrent = true;
            }
        }

        if (isCurrent && ReferenceEquals(_currentRun, run))
        {
            OnStateChanged();
        }
    }

    private async Task RescanLoopAsync(WatchFolderRun run)
    {
        var ct = run.CancellationSource.Token;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                ScanFolder(run, run.Options.WatchPath);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (IsExpectedFolderScanException(ex))
            {
                Debug.WriteLine($"WatchFolder rescan failed: {ex}");
            }
        }
    }

    private async Task ProcessFileAsync(
        WatchFolderRun run,
        string filePath,
        CompleteFile completeFile,
        CancellationToken ct
    )
    {
        filePath = Path.GetFullPath(filePath);
        var fileName = Path.GetFileName(filePath);
        var fingerprint = CreateFingerprint(filePath, completeFile.Version);
        string? committedOutputPath = null;
        if (!_activeFiles.TryAdd(filePath, run))
        {
            return;
        }

        try
        {
            // Inside the try so a throwing state notification still runs the finally that
            // releases this run's reservation; _activeFiles is never cleared on stop.
            SetCurrentlyProcessing(run, fileName);
            ct.ThrowIfCancellationRequested();
            if (!IsRunCurrentAndLive(run) || IsKnownFingerprint(run, fingerprint))
            {
                return;
            }

            WatchFolderTranscriptionResult? result;
            try
            {
                result = await TranscribeWithReadinessRetryAsync(
                    run,
                    filePath,
                    completeFile,
                    ct
                );
            }
            // FileTranscriptionProcessor wraps the decode failure in its user-facing message.
            catch (Exception ex) when (ex is UnauthorizedAccessException or AudioDecodeException or { InnerException: AudioDecodeException }
                && IsRunCurrentAndLive(run) && ReadAccessDenied(filePath))
            {
                // Access changed after the file was found complete. A confirmed input denial can
                // recover without a new fingerprint. Never retry an export failure.
                ReportDeniedSource(run, filePath);
                return;
            }

            ct.ThrowIfCancellationRequested();
            if (result is null || !IsRunCurrentAndLive(run))
            {
                return;
            }

            if (run.Options.DeleteSource && !HasTextToExport(run.Options.OutputFormat, result))
            {
                AddProcessedFingerprint(run, fingerprint);
                AddHistory(
                    run,
                    new WatchFolderHistoryItem
                    {
                        Id = Guid.NewGuid().ToString(),
                        FileName = fileName,
                        ProcessedAtUtc = DateTime.UtcNow,
                        OutputPath = "",
                        Success = true,
                        ErrorMessage = Loc.Instance["FileTranscription.NoTextRecognized"],
                    }
                );
                return;
            }

            var outputFolder = string.IsNullOrWhiteSpace(run.Options.OutputPath)
                ? run.Options.WatchPath
                : run.Options.OutputPath!;
            Directory.CreateDirectory(outputFolder);

            var artifact = WatchFolderExportBuilder.Build(
                run.Options.OutputFormat,
                result,
                fileName,
                ResolveEngineName(result),
                DateTime.Now
            );
            ct.ThrowIfCancellationRequested();
            if (!IsRunCurrentAndLive(run))
            {
                return;
            }

            string outputPath;
            try
            {
                outputPath = CommitExport(
                    outputFolder,
                    Path.GetFileNameWithoutExtension(filePath),
                    artifact,
                    ct
                );
            }
            catch (AtomicFileWriteIndeterminateCommitException ex)
            {
                // The export landed — only its crash durability is unknown — so the
                // failure history entry must still point at the transcript on disk.
                committedOutputPath = ex.PublishedPath;
                throw;
            }

            committedOutputPath = outputPath;

            string? sourceKeptReason = null;
            if (run.Options.DeleteSource && result.Warning is null)
            {
                // The export write ignores the token; re-check so a Stop that lands mid-commit
                // can't still delete the source.
                ct.ThrowIfCancellationRequested();
                if (!IsRunCurrentAndLive(run))
                {
                    return;
                }

                try
                {
                    sourceKeptReason = DeleteSource(filePath, completeFile.Status);
                }
                catch (Exception ex)
                {
                    sourceKeptReason =
                        $"Transcribed, but the source file could not be deleted: {ex.Message}";
                    Debug.WriteLine($"WatchFolder source deletion failed: {ex}");
                }
            }

            ct.ThrowIfCancellationRequested();
            if (!IsRunCurrentAndLive(run))
            {
                return;
            }

            AddProcessedFingerprint(run, fingerprint);
            AddHistory(
                run,
                new WatchFolderHistoryItem
                {
                    Id = Guid.NewGuid().ToString(),
                    FileName = fileName,
                    ProcessedAtUtc = DateTime.UtcNow,
                    OutputPath = outputPath,
                    Success = true,
                    ErrorMessage = result.Warning ?? sourceKeptReason,
                }
            );
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (FileNotFoundException) when (!File.Exists(filePath))
        {
            Debug.WriteLine($"WatchFolder skipped deleted file: {filePath}");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"WatchFolder transcription failed: {ex.Message}");
            if (!IsRunCurrentAndLive(run))
            {
                return;
            }

            AddFailedFingerprint(run, fingerprint);
            AddHistory(
                run,
                new WatchFolderHistoryItem
                {
                    Id = Guid.NewGuid().ToString(),
                    FileName = fileName,
                    ProcessedAtUtc = DateTime.UtcNow,
                    // A failure after CommitExport still left the transcript on disk — record
                    // where, or the user can't find it once DeleteSource removed the original.
                    OutputPath = committedOutputPath ?? "",
                    Success = false,
                    ErrorMessage = ex.Message,
                }
            );
        }
        finally
        {
            _activeFiles.TryRemove(new KeyValuePair<string, WatchFolderRun>(filePath, run));
            ClearCurrentlyProcessing(run);
        }
    }

    /// <returns>
    ///     <see langword="null" /> when the file changed or is being written to. The next scan
    ///     queues it again.
    /// </returns>
    private async Task<WatchFolderTranscriptionResult?> TranscribeWithReadinessRetryAsync(
        WatchFolderRun run,
        string filePath,
        CompleteFile completeFile,
        CancellationToken ct
    )
    {
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var writers = CheckWriters(filePath);
            if (
                writers.State is WatchFolderWriterState.Writing
                || writers.Status != completeFile.Status
                || WatchFolderFileVersion.TryRead(filePath) != completeFile.Version
            )
            {
                return null;
            }

            try
            {
                return await run.TranscribeHandler(
                    new WatchFolderTranscriptionRequest(filePath),
                    ct
                );
            }
            catch (WatchFolderNotReadyException)
                when (attempt < ReadinessRetryAttemptLimit)
            {
                var multiplier = 1 << (attempt - 1);
                var delay = TimeSpan.FromTicks(
                    s_readinessRetryBaseDelay.Ticks * multiplier
                );
                await _readinessRetryDelay(delay, ct);
            }
        }
    }

    private static string CommitExport(
        string outputFolder,
        string baseName,
        WatchFolderExportArtifact artifact,
        CancellationToken ct
    )
    {
        ct.ThrowIfCancellationRequested();

        for (var attempt = 0; attempt < MaxExportPathAttempts; attempt++)
        {
            var fileName = attempt == 0
                ? $"{baseName}.{artifact.FileExtension}"
                : $"{baseName} ({attempt}).{artifact.FileExtension}";
            var outputPath = Path.Join(outputFolder, fileName);
            if (PathIsOccupied(outputPath))
            {
                continue;
            }

            try
            {
                AtomicFileWrite.WriteAllTextCreateNew(outputPath, artifact.Content);
                return outputPath;
            }
            catch (IOException ex)
                when (ex is not AtomicFileWriteIndeterminateCommitException
                      && PathIsOccupied(outputPath))
            {
                // Another actor claimed the candidate after the fast-path check; try the
                // next suffix.
            }
        }

        throw new IOException(
            $"Could not create a unique watch-folder export for '{baseName}.{artifact.FileExtension}' "
            + $"after {MaxExportPathAttempts} attempts."
        );
    }

    // A directory on the candidate name also blocks the export move, so treat it as taken.
    private static bool PathIsOccupied(string path)
    {
        return File.Exists(path) || Directory.Exists(path);
    }

    // Subtitle files hold the segments' text, which can differ from the full text.
    private static bool HasTextToExport(
        WatchFolderOutputFormat format,
        WatchFolderTranscriptionResult result
    )
    {
        return format is WatchFolderOutputFormat.Srt or WatchFolderOutputFormat.Vtt
               && result.Segments.Count > 0
            ? result.Segments.Any(segment => !string.IsNullOrWhiteSpace(segment.Text))
            : !string.IsNullOrWhiteSpace(result.Text);
    }

    private static string ResolveEngineName(WatchFolderTranscriptionResult result)
    {
        if (
            !string.IsNullOrWhiteSpace(result.EngineId)
            && !string.IsNullOrWhiteSpace(result.ModelId)
        )
        {
            return $"{result.EngineId} / {result.ModelId}";
        }

        return result.EngineId ?? result.ModelId ?? "Default";
    }

    private bool IsRunCurrentAndLive(WatchFolderRun run)
    {
        return ReferenceEquals(_currentRun, run)
               && !run.CancellationSource.IsCancellationRequested;
    }

    private void SetCurrentlyProcessing(WatchFolderRun run, string fileName)
    {
        lock (_stateGate)
        {
            if (!ReferenceEquals(_currentRun, run) || run.CancellationSource.IsCancellationRequested)
            {
                return;
            }

            _currentlyProcessing = fileName;
            _currentlyProcessingRun = run;
        }

        if (IsRunCurrentAndLive(run))
        {
            OnStateChanged();
        }
    }

    private void ClearCurrentlyProcessing(WatchFolderRun run)
    {
        lock (_stateGate)
        {
            if (
                !ReferenceEquals(_currentRun, run)
                || !ReferenceEquals(_currentlyProcessingRun, run)
            )
            {
                return;
            }

            _currentlyProcessing = null;
            _currentlyProcessingRun = null;
        }

        if (IsRunCurrentAndLive(run))
        {
            OnStateChanged();
        }
    }

    internal bool OwnsActiveFile(WatchFolderRun run, string filePath)
    {
        return _activeFiles.TryGetValue(Path.GetFullPath(filePath), out var owner)
               && ReferenceEquals(owner, run);
    }

    /// <summary>
    ///     Reading either file is best effort, matching the loaders these stores replaced: an
    ///     unreadable one degrades to empty. Safe — an update still reloads through the store,
    ///     which refuses to overwrite a primary it could not read.
    /// </summary>
    private ImmutableArray<WatchFolderHistoryItem> ReadHistory()
    {
        try
        {
            return _historyStore.Current;
        }
        catch (Exception ex) when (IsExpectedPersistenceException(ex))
        {
            Debug.WriteLine($"Failed to load watch folder history: {ex}");
            return [];
        }
    }

    private ImmutableHashSet<string> ReadProcessedFingerprints()
    {
        try
        {
            return _processedFingerprintsStore.Current;
        }
        catch (Exception ex) when (IsExpectedPersistenceException(ex))
        {
            Debug.WriteLine($"Failed to load watch folder processed fingerprints: {ex}");
            return ImmutableHashSet<string>.Empty;
        }
    }

    private bool IsKnownFingerprint(WatchFolderRun run, string fingerprint)
    {
        if (ReadProcessedFingerprints().Contains(fingerprint))
        {
            return true;
        }

        lock (run.FailedFingerprintsGate)
        {
            return run.FailedFingerprints.Contains(fingerprint);
        }
    }

    private void AddProcessedFingerprint(WatchFolderRun run, string fingerprint)
    {
        if (!IsRunCurrentAndLive(run))
        {
            return;
        }

        var added = false;
        try
        {
            _processedFingerprintsStore.Update(
                current =>
                {
                    if (!IsRunCurrentAndLive(run) || current.Contains(fingerprint))
                    {
                        return current;
                    }

                    added = true;
                    return current.Add(fingerprint);
                }
            );
        }
        catch (Exception ex) when (IsExpectedPersistenceException(ex))
        {
            throw new IOException(
                $"Failed to persist watch folder processed fingerprints: {ex.Message}",
                ex
            );
        }

        if (!added)
        {
            return;
        }

        lock (run.FailedFingerprintsGate)
        {
            run.FailedFingerprints.Remove(fingerprint);
        }
    }

    private static void AddFailedFingerprint(WatchFolderRun run, string fingerprint)
    {
        lock (run.FailedFingerprintsGate)
        {
            run.FailedFingerprints.Add(fingerprint);
        }
    }

    private bool AddHistory(WatchFolderRun run, WatchFolderHistoryItem item)
    {
        var added = false;
        try
        {
            _historyStore.Update(
                current =>
                {
                    if (
                        !ReferenceEquals(_currentRun, run)
                        || run.CancellationSource.IsCancellationRequested
                    )
                    {
                        return current;
                    }

                    added = true;
                    var next = current.Insert(0, item);
                    return next.Length > 100
                        ? next.RemoveRange(100, next.Length - 100)
                        : next;
                }
            );
        }
        catch (Exception ex) when (IsExpectedPersistenceException(ex))
        {
            Debug.WriteLine($"Failed to save watch folder history: {ex}");
            // A published primary with an unconfirmed directory sync is already visible.
            if (ex is not AtomicFileWriteIndeterminateCommitException published
                || published.PublishedPath != _historyStore.FilePath)
            {
                return false;
            }
        }

        if (!added)
        {
            return false;
        }

        if (IsRunCurrentAndLive(run))
        {
            FileProcessed?.Invoke(this, item);
        }

        if (IsRunCurrentAndLive(run))
        {
            OnStateChanged();
        }

        return true;
    }

    // ffmpeg can report a permission denial as a decode failure. Never infer
    // that from the message, or from failure to acquire an exclusive lock.
    private static bool ReadAccessDenied(string path)
    {
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return File.Exists(path);
        }
        catch (IOException)
        {
            return false;
        }
    }

    private void ReportDeniedSource(WatchFolderRun run, string path)
    {
        if (!File.Exists(path) || !run.DeniedFiles.TryAdd(path, 0))
            return;

        var recorded = AddHistory(run, new WatchFolderHistoryItem
        {
            Id = Guid.NewGuid().ToString(),
            FileName = Path.GetFileName(path),
            ProcessedAtUtc = DateTime.UtcNow,
            OutputPath = "",
            Success = false,
            ErrorMessage = Loc.Instance["FileTranscription.WatchFolderPermissionDenied"],
        });
        if (!recorded)
            run.ForgetDenial(path);
    }

    /// <returns>Why the file was kept, or <see langword="null" />.</returns>
    private static string? DeleteSource(string filePath, WatchFolderFileStatus? status)
    {
        if (!File.Exists(filePath))
        {
            return null;
        }

        if (status is null)
        {
            return Loc.Instance["FileTranscription.SourceKeptUnknownWriter"];
        }

        return WatchFolderSourceFile.TryDelete(filePath, status.Value)
            ? null
            : Loc.Instance["FileTranscription.SourceKeptChanged"];
    }

    private static string CreateFingerprint(string path, WatchFolderFileVersion version)
    {
        // path+size+mtime is cheaper than a content hash for large audio files
        // and is stable once the file stops changing.
        return $"{Path.GetFullPath(path)}|{version.Length}|{version.LastWriteTicks}";
    }

    private void OnStateChanged()
    {
        try
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            // A notification subscriber must not abort lifecycle cleanup (worker drain / CTS disposal).
            Debug.WriteLine($"WatchFolder StateChanged subscriber threw: {ex}");
        }
    }

    private static bool IsExpectedFolderScanException(Exception ex)
    {
        return ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException;
    }

    private static bool IsExpectedPersistenceException(Exception ex)
    {
        return ex
            is IOException
            or UnauthorizedAccessException
            or DirectoryNotFoundException
            or JsonException
            or NotSupportedException;
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    internal readonly record struct PendingFile(WatchFolderFileVersion Version, long QuietSince);

    private readonly record struct CompleteFile(
        WatchFolderFileVersion Version,
        WatchFolderFileStatus? Status
    );

    internal sealed class WatchFolderRun
    {
        private int _cancellationSourceDisposed;
        private Exception? _workerFailure;

        internal WatchFolderRun(
            CancellationTokenSource cancellationSource,
            WatchFolderOptions options,
            Func<
                WatchFolderTranscriptionRequest,
                CancellationToken,
                Task<WatchFolderTranscriptionResult>
            > transcribeHandler,
            FileSystemWatcher watcher
        )
        {
            CancellationSource = cancellationSource;
            Options = options;
            TranscribeHandler = transcribeHandler;
            Watcher = watcher;
        }

        internal CancellationTokenSource CancellationSource { get; }
        internal WatchFolderOptions Options { get; }

        internal Func<
            WatchFolderTranscriptionRequest,
            CancellationToken,
            Task<WatchFolderTranscriptionResult>
        > TranscribeHandler { get; }

        internal FileSystemWatcher Watcher { get; }
        internal ConcurrentQueue<string> PendingFiles { get; } = [];

        internal ConcurrentDictionary<string, PendingFile> QueuedFiles { get; } = new(
            StringComparer.Ordinal
        );

        internal ConcurrentDictionary<string, byte> DeniedFiles { get; } = new(StringComparer.Ordinal);
        internal void ForgetDenial(string path) => DeniedFiles.TryRemove(path, out _);

        internal Lock FailedFingerprintsGate { get; } = new();
        internal HashSet<string> FailedFingerprints { get; } = new(StringComparer.Ordinal);
        internal Exception? WorkerFailure => Volatile.Read(ref _workerFailure);
        internal Task WorkerCompletion { get; private set; } = Task.CompletedTask;
        internal Task RetiredCleanup { get; private set; } = Task.CompletedTask;

        internal void SetWorkers(Task queueWorker, Task rescanWorker)
        {
            WorkerCompletion = Task.WhenAll(queueWorker, rescanWorker);
        }

        internal void SetRetiredCleanup(Task retiredCleanup)
        {
            RetiredCleanup = retiredCleanup;
        }

        internal bool TrySetWorkerFailure(Exception failure)
        {
            return Interlocked.CompareExchange(ref _workerFailure, failure, null) is null;
        }

        internal void DisposeCancellationSource()
        {
            if (Interlocked.Exchange(ref _cancellationSourceDisposed, 1) == 0)
            {
                CancellationSource.Dispose();
            }
        }
    }
}
