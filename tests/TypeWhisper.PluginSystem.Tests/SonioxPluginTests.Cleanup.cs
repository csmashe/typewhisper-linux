using System.Collections.Concurrent;
using System.Net;
using TypeWhisper.Plugin.Soniox;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginSystem.Tests;

// Remote cleanup against a stub that keeps files and jobs the way Soniox documents it.
public partial class SonioxPluginTests
{
    private const string FilePath = "/v1/files/file-1";
    private const string JobPath = "/v1/transcriptions/job-1";
    private static readonly TimeSpan s_firstRetry = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan s_attemptBudget = TimeSpan.FromSeconds(4);

    [Fact]
    public async Task Cleanup_DeletesTranscriptionAndFileAfterSuccess()
    {
        using var run = await CleanupRun.StartAsync("completed");

        await run.TranscribeAsync();
        await run.Plugin.LastCleanupTask;

        run.AssertNothingLeft();
        Assert.DoesNotContain(run.Host.Logs, log => log.Level == PluginLogLevel.Warning);
    }

    [Theory]
    [InlineData("error")]
    [InlineData("failed")]
    public async Task Cleanup_DeletesTranscriptionAndFileAfterJobErrorWithoutDelayingIt(string status)
    {
        using var run = await CleanupRun.StartAsync(status);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        run.Server.RespondToDelete = async (_, _, ct) =>
        {
            await release.Task.WaitAsync(ct);
            return null;
        };

        await Assert.ThrowsAsync<PluginRequestException>(() => run.TranscribeAsync());
        Assert.False(run.Plugin.LastCleanupTask.IsCompleted);
        release.SetResult();
        await run.Plugin.LastCleanupTask;

        run.AssertNothingLeft();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cleanup_RetriesUntilAnAbandonedJobFinishes(bool cancel)
    {
        using var run = await CleanupRun.StartAsync("processing", maxPollAttempts: cancel ? 100_000 : 2);
        await run.AbandonAsync(cancel);
        await run.Plugin.LastCleanupTask;

        Assert.False(run.Server.FileExists);
        Assert.True(run.Server.JobExists);

        foreach (var seconds in new[] { 2, 4, 8, 16, 30, 30 })
            await run.AdvancePastAsync(TimeSpan.FromSeconds(seconds));
        await run.WaitForTimerAsync(TimeSpan.FromSeconds(30));
        Assert.True(run.Server.JobExists);
        Assert.Equal(7, run.Server.DeleteCount(JobPath));

        run.Server.JobStatus = "completed";
        await run.AdvancePastAsync(TimeSpan.FromSeconds(30));
        await run.WaitUntilSettledAsync();

        run.AssertNothingLeft();
        Assert.Equal(1, run.Server.DeleteCount(FilePath));
    }

    [Fact]
    public async Task Cleanup_DeletesAQueuedJobThatFailsBecauseItsFileIsGone()
    {
        using var run = await CleanupRun.StartAsync("queued", maxPollAttempts: 2);
        await run.AbandonAsync(cancel: false);
        await run.Plugin.LastCleanupTask;

        // The job needs a second try unless the file went first.
        if (run.Server.JobExists)
            await run.AdvancePastAsync(s_firstRetry);
        await run.WaitUntilSettledAsync();

        run.AssertNothingLeft();
    }

    [Theory]
    [InlineData(FilePath, HttpStatusCode.InternalServerError)]
    [InlineData(FilePath, HttpStatusCode.TooManyRequests)]
    [InlineData(FilePath, null)]
    [InlineData(JobPath, HttpStatusCode.InternalServerError)]
    [InlineData(JobPath, HttpStatusCode.TooManyRequests)]
    [InlineData(JobPath, null)]
    public async Task Cleanup_FailedDeleteDoesNotStopTheOtherAndIsRetried(string failing, HttpStatusCode? status)
    {
        using var run = await CleanupRun.StartAsync("completed");
        run.Server.RespondToDelete = async (path, attempt, _) =>
        {
            if (path != failing || attempt > 1)
                return null;
            // A 429 holds back every deletion, so the other one has to go first.
            await CleanupRun.WaitUntilAsync(() => failing == FilePath ? !run.Server.JobExists : !run.Server.FileExists);
            return status is { } code
                ? JsonResponse("{}", code)
                : throw new HttpRequestException("Invalid status line: soniox-key");
        };

        await run.TranscribeAsync();
        await run.Plugin.LastCleanupTask;

        Assert.Equal(failing == FilePath, run.Server.FileExists);
        Assert.Equal(failing == JobPath, run.Server.JobExists);
        Assert.DoesNotContain(run.Host.Logs, log => log.Message.Contains("soniox-key", StringComparison.Ordinal));

        await run.AdvancePastAsync(s_firstRetry);
        await run.WaitUntilSettledAsync();

        run.AssertNothingLeft();
    }

    [Theory]
    [InlineData(FilePath)]
    [InlineData(JobPath)]
    public async Task Cleanup_StalledDeleteDoesNotStopTheOtherAndIsRetried(string stalling)
    {
        using var run = await CleanupRun.StartAsync("completed");
        run.Server.RespondToDelete = async (path, attempt, ct) =>
        {
            if (path == stalling && attempt == 1)
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return null;
        };

        await run.TranscribeAsync();
        await CleanupRun.WaitUntilAsync(() => stalling == FilePath ? !run.Server.JobExists : !run.Server.FileExists);
        await run.AdvancePastAsync(s_attemptBudget);
        await run.Plugin.LastCleanupTask.WaitAsync(CleanupRun.HangGuard);

        await run.AdvancePastAsync(s_firstRetry);
        await run.WaitUntilSettledAsync();

        run.AssertNothingLeft();
    }

    [Fact]
    public async Task Cleanup_TreatsNotFoundAsDeleted()
    {
        using var run = await CleanupRun.StartAsync("completed");
        run.Server.RespondToDelete = (_, _, _) =>
            Task.FromResult<HttpResponseMessage?>(JsonResponse("{}", HttpStatusCode.NotFound));

        await run.TranscribeAsync();
        await run.Plugin.LastCleanupTask;

        Assert.Equal(0, run.Clock.ActiveTimerCount);
        Assert.Equal(1, run.Server.DeleteCount(FilePath));
        Assert.Equal(1, run.Server.DeleteCount(JobPath));
        Assert.DoesNotContain(run.Host.Logs, log => log.Level == PluginLogLevel.Warning);
    }

    [Fact]
    public async Task Cleanup_ReadsTheStatusWithoutWaitingForTheBody()
    {
        using var run = await CleanupRun.StartAsync("completed");
        run.Server.RespondToDelete = (_, _, _) => Task.FromResult<HttpResponseMessage?>(
            new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StalledContent() });

        await run.TranscribeAsync();
        await run.Plugin.LastCleanupTask.WaitAsync(CleanupRun.HangGuard);

        Assert.Equal(0, run.Clock.ActiveTimerCount);
    }

    [Fact]
    public async Task Cleanup_StopsOnUnauthorizedAndLogsNoSecrets()
    {
        using var run = await CleanupRun.StartAsync("completed");
        run.Server.RespondToDelete = (_, _, _) => Task.FromResult<HttpResponseMessage?>(JsonResponse(
            """{ "message": "Bad key soniox-key for Secret words" }""", HttpStatusCode.Unauthorized));

        await run.TranscribeAsync();
        await run.Plugin.LastCleanupTask;

        Assert.Equal(0, run.Clock.ActiveTimerCount);
        Assert.Equal(1, run.Server.DeleteCount(FilePath));
        Assert.Equal(1, run.Server.DeleteCount(JobPath));
        Assert.Equal(2, run.Host.Logs.Count(log => log.Message.Contains("401", StringComparison.Ordinal)));
        Assert.DoesNotContain(run.Host.Logs, log =>
            log.Message.Contains("soniox-key", StringComparison.Ordinal)
            || log.Message.Contains("Secret words", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Cleanup_GivesUpAfterTheOverallLimit()
    {
        using var run = await CleanupRun.StartAsync("processing", maxPollAttempts: 2);
        await run.AbandonAsync(cancel: false);
        await run.Plugin.LastCleanupTask;
        await run.WaitForTimerAsync(s_firstRetry);

        run.Clock.Advance(TimeSpan.FromMinutes(30));
        await CleanupRun.WaitUntilAsync(() =>
            run.Host.Logs.Any(log => log.Message.Contains("gave up", StringComparison.Ordinal)));
        await run.WaitUntilSettledAsync();

        Assert.Equal(1, run.Server.DeleteCount(JobPath));
    }

    [Fact]
    public async Task Deactivate_WaitsForTheFirstCleanupAttemptAfterACancel()
    {
        using var run = await CleanupRun.StartAsync("processing", maxPollAttempts: 100_000);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        run.Server.RespondToDelete = async (_, _, ct) =>
        {
            await release.Task.WaitAsync(ct);
            return null;
        };

        // The cancel itself surfaces while the deletes are still held.
        await run.AbandonAsync(cancel: true);
        run.Server.JobStatus = "completed";
        var deactivation = run.Plugin.DeactivateAsync();
        Assert.False(deactivation.IsCompleted);

        release.SetResult();
        await deactivation.WaitAsync(CleanupRun.HangGuard);
        run.AssertNothingLeft();
    }

    [Fact]
    public async Task Deactivate_DoesNotWaitForRetriesAndDisposeStopsThemQuietly()
    {
        using var run = await CleanupRun.StartAsync("processing", maxPollAttempts: 2);
        await run.AbandonAsync(cancel: false);
        await run.Plugin.LastCleanupTask;
        await run.WaitForTimerAsync(s_firstRetry);

        await run.Plugin.DeactivateAsync().WaitAsync(CleanupRun.HangGuard);
        Assert.NotEqual(0, run.Clock.ActiveTimerCount);

        // Stop during a request, so the HttpClient closes underneath it.
        var retryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        run.Server.RespondToDelete = async (_, _, ct) =>
        {
            retryStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return null;
        };
        run.Clock.Advance(s_firstRetry);
        await retryStarted.Task.WaitAsync(CleanupRun.HangGuard);
        var warnings = run.Host.Logs.Count(log => log.Level >= PluginLogLevel.Warning);

        run.Plugin.Dispose();
        await run.WaitUntilSettledAsync();

        Assert.Equal(2, run.Server.DeleteCount(JobPath));
        Assert.Equal(warnings, run.Host.Logs.Count(log => log.Level >= PluginLogLevel.Warning));
    }

    [Fact]
    public async Task Cleanup_RetriesWithTheRegionAndKeyOfTheJob()
    {
        using var run = await CleanupRun.StartAsync("processing", maxPollAttempts: 2, region: "eu");
        await run.AbandonAsync(cancel: false);
        await run.Plugin.LastCleanupTask;

        run.Plugin.SetRegion("jp");
        await run.Plugin.SetApiKeyAsync("other-key");
        run.Server.JobStatus = "completed";
        await run.AdvancePastAsync(s_firstRetry);
        await run.WaitUntilSettledAsync();

        run.AssertNothingLeft();
        Assert.Equal(3, run.Server.Deletes.Count);
        Assert.All(run.Server.Deletes, delete =>
        {
            Assert.Equal("api.eu.soniox.com", delete.Host);
            Assert.Equal("Bearer soniox-key", delete.Authorization);
        });
    }

    private sealed class CleanupRun : IDisposable
    {
        // Only guards against a hang; the retries run on the stepping clock.
        public static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);

        private CleanupRun(string jobStatus, int maxPollAttempts)
        {
            Server = new StatefulSonioxServer { JobStatus = jobStatus };
            Plugin = new SonioxPlugin(
                new HttpClient(Server), pollDelay: TimeSpan.Zero, maxPollAttempts: maxPollAttempts, timeProvider: Clock);
        }

        public StatefulSonioxServer Server { get; }
        public SonioxPlugin Plugin { get; }
        public SteppingClock Clock { get; } = new(new DateTimeOffset(2026, 12, 30, 9, 0, 0, TimeSpan.Zero));
        public TestPluginHostServices Host { get; } = new() { Secrets = { ["api-key"] = "soniox-key" } };

        public static async Task<CleanupRun> StartAsync(string jobStatus, int maxPollAttempts = 2, string region = "us")
        {
            var run = new CleanupRun(jobStatus, maxPollAttempts);
            run.Host.SetSetting("region", region);
            await run.Plugin.ActivateAsync(run.Host);
            return run;
        }

        public Task<PluginTranscriptionResult> TranscribeAsync(CancellationToken ct = default) =>
            Plugin.TranscribeAsync([1, 2, 3], "en", translate: false, prompt: null, ct).WaitAsync(HangGuard, CancellationToken.None);

        /// <summary>Ends a transcription by cancel or poll timeout while its job still runs.</summary>
        public async Task AbandonAsync(bool cancel)
        {
            if (!cancel)
            {
                await Assert.ThrowsAsync<TimeoutException>(() => TranscribeAsync());
                return;
            }

            using var cts = new CancellationTokenSource();
            Server.OnPoll = cts.Cancel;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TranscribeAsync(cts.Token));
        }

        public Task WaitForTimerAsync(TimeSpan dueIn) => WaitUntilAsync(() => Clock.HasTimerDueIn(dueIn));

        public async Task AdvancePastAsync(TimeSpan dueIn)
        {
            await WaitForTimerAsync(dueIn);
            Clock.Advance(dueIn);
        }

        public Task WaitUntilSettledAsync() => WaitUntilAsync(() => Clock.ActiveTimerCount == 0);

        public static async Task WaitUntilAsync(Func<bool> condition)
        {
            using var guard = new CancellationTokenSource(HangGuard);
            while (!condition())
                await Task.Delay(5, guard.Token);
        }

        public void AssertNothingLeft()
        {
            Assert.False(Server.FileExists);
            Assert.False(Server.JobExists);
        }

        public void Dispose() => Plugin.Dispose();
    }

    private sealed class StalledContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            Task.Delay(Timeout.InfiniteTimeSpan);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class StatefulSonioxServer : HttpMessageHandler
    {
        private volatile string _jobStatus = "completed";
        private volatile bool _fileExists;
        private volatile bool _jobExists;

        public string JobStatus
        {
            get => _jobStatus;
            set => _jobStatus = value;
        }

        public bool FileExists => _fileExists;
        public bool JobExists => _jobExists;
        public Action? OnPoll { get; set; }

        /// <summary>Gets the path and its attempt number; null falls through to the stub's own answer.</summary>
        public Func<string, int, CancellationToken, Task<HttpResponseMessage?>>? RespondToDelete { get; set; }

        public ConcurrentQueue<(string Path, string Host, string? Authorization)> Deletes { get; } = [];

        public int DeleteCount(string path) => Deletes.Count(delete => delete.Path == path);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            switch (request.Method.Method, path)
            {
                case ("POST", "/v1/files"):
                    _fileExists = true;
                    return JsonResponse("""{ "id": "file-1" }""", HttpStatusCode.Created);
                case ("POST", "/v1/transcriptions"):
                    _jobExists = true;
                    return JsonResponse("""{ "id": "job-1", "status": "queued" }""", HttpStatusCode.Created);
                case ("GET", JobPath):
                    OnPoll?.Invoke();
                    return JsonResponse($$"""{ "status": "{{JobStatus}}", "audio_duration_ms": 1000 }""");
                case ("GET", JobPath + "/transcript"):
                    return JsonResponse("""{ "text": "Secret words", "tokens": [] }""");
                case ("DELETE", FilePath or JobPath):
                    Deletes.Enqueue((path, request.RequestUri.Host, request.Headers.Authorization?.ToString()));
                    if (RespondToDelete is { } respond
                        && await respond(path, DeleteCount(path), cancellationToken) is { } response)
                        return response;
                    return path == FilePath ? DeleteFile() : DeleteJob();
                default:
                    throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
            }
        }

        private HttpResponseMessage DeleteFile()
        {
            if (!_fileExists)
                return JsonResponse("{}", HttpStatusCode.NotFound);

            _fileExists = false;
            // A job that has not started fails with file_not_found; a running one keeps going.
            if (JobStatus == "queued")
                JobStatus = "error";
            return NoContentResponse();
        }

        private HttpResponseMessage DeleteJob()
        {
            if (!_jobExists)
                return JsonResponse("{}", HttpStatusCode.NotFound);

            if (JobStatus is "queued" or "processing")
                return JsonResponse("""{ "error_type": "transcription_invalid_state" }""", HttpStatusCode.Conflict);

            _jobExists = false;
            return NoContentResponse();
        }
    }
}
