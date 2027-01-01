using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Moq;
using TypeWhisper.Plugin.AssemblyAi;
using TypeWhisper.Plugin.Gladia;
using TypeWhisper.Plugin.Soniox;
using TypeWhisper.Plugin.Speechmatics;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginSystem.Tests;

/// <summary>
///     Status checks and transcript fetches of the four plugins that submit a job and ask for its result.
///     Waits pass at once on a virtual clock.
/// </summary>
public class ProviderJobPollingTests
{
    private const string AssemblyAi = "AssemblyAI";
    private const string Gladia = "Gladia";
    private const string Soniox = "Soniox";
    private const string Speechmatics = "Speechmatics";
    private const string Status = "status";
    private const string Transcript = "transcript";

    // Only a guard against a hung test; no assertion depends on it.
    private static readonly TimeSpan s_hangGuard = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan s_requestTimeout = TimeSpan.FromSeconds(30);
    private static readonly double[] s_retryWaits = [1, 2, 4, 8, 15];

    // Only Soniox and Speechmatics fetch the transcript separately.
    private static readonly (string Provider, string Request)[] s_requests =
    [
        (AssemblyAi, Status), (Gladia, Status), (Soniox, Status), (Speechmatics, Status),
        (Soniox, Transcript), (Speechmatics, Transcript),
    ];

    public static TheoryData<string> Providers => new(AssemblyAi, Gladia, Soniox, Speechmatics);

    public static TheoryData<string, string> Requests
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var (provider, request) in s_requests)
                data.Add(provider, request);
            return data;
        }
    }

    public static TheoryData<string, string, string> TransientFailures => WithRequests(
        "408", "429", "500", "502", "503", "504", "502 string", "network", "timeout", "html", "cut", "empty", "array", "charset", "stall");

    public static TheoryData<string, string, string> PermanentFailures => WithRequests("400", "401", "403", "404");

    [Theory]
    [MemberData(nameof(TransientFailures))]
    public async Task OnePassingFailureIsRepeated(string provider, string request, string failure)
    {
        var job = new Job(provider);
        job.Answers(request).Enqueue(job.Failure(failure));

        var result = await job.RunAsync();

        Assert.Equal("hello", result.Text);
        Assert.Equal(2, job.Count(request));
        job.AssertOneJobAndOneCleanupAtTheEnd();
    }

    [Theory]
    [MemberData(nameof(Requests))]
    public async Task FiveFailuresInARowWaitLongerEachTimeAndThenSucceed(string provider, string request)
    {
        var job = new Job(provider);
        foreach (var failure in new[] { "503", "html", "network", "stall", "429" })
            job.Answers(request).Enqueue(job.Failure(failure));

        var result = await job.RunAsync();

        Assert.Equal("hello", result.Text);
        Assert.Equal(s_retryWaits, job.Clock.Waits.TakeLast(5));
        job.AssertOneJobAndOneCleanupAtTheEnd();
    }

    [Theory]
    [MemberData(nameof(Requests))]
    public async Task SixFailuresInARowReportTheProvidersError(string provider, string request)
    {
        var job = new Job(provider);
        for (var i = 0; i < 6; i++)
            job.Answers(request).Enqueue(job.Failure("503"));

        var ex = await Assert.ThrowsAsync<PluginRequestException>(() => job.RunAsync());

        Assert.Equal(PluginRequestFailureKind.ServerError, ex.FailureKind);
        Assert.Equal(503, ex.HttpStatusCode);
        Assert.Equal(6 + job.CleanupChecks, job.Count(request));
        Assert.Equal(s_retryWaits, job.Clock.Waits.TakeLast(5));
        job.AssertOneJobAndOneCleanupAtTheEnd();
    }

    [Theory]
    [MemberData(nameof(Requests))]
    public async Task UnreadableAnswersAreReportedWithoutTheParserError(string provider, string request)
    {
        var job = new Job(provider);
        for (var i = 0; i < 6; i++)
            job.Answers(request).Enqueue(job.Failure(i % 2 == 0 ? "cut" : "html"));

        var ex = await Assert.ThrowsAsync<PluginRequestException>(() => job.RunAsync());

        Assert.Equal($"{provider} returned an invalid or incomplete response.", ex.Message);
        Assert.Equal(PluginRequestFailureKind.OutputIncomplete, ex.FailureKind);
        job.AssertOneJobAndOneCleanupAtTheEnd();
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task ASuccessfulCheckResetsTheFailureCount(string provider)
    {
        var job = new Job(provider);
        var answers = job.Answers(Status);
        for (var round = 0; round < 3; round++)
        {
            for (var i = 0; i < 5; i++)
                answers.Enqueue(job.Failure("503"));
            answers.Enqueue(job.Running);
        }

        var result = await job.RunAsync();

        Assert.Equal("hello", result.Text);
        job.AssertOneJobAndOneCleanupAtTheEnd();
    }

    [Theory]
    [InlineData(7, 7)]
    [InlineData(30, 30)]
    [InlineData(3600, 60)]
    // A zero gives no usable wait, so the usual one applies.
    [InlineData(0, 1)]
    public async Task RetryAfterReplacesTheWaitUpToAMinute(int retryAfterSeconds, int expectedWait)
    {
        foreach (var (provider, request) in s_requests)
        {
            var job = new Job(provider);
            job.Answers(request).Enqueue(job.Failure("429", TimeSpan.FromSeconds(retryAfterSeconds)));

            var result = await job.RunAsync();

            Assert.Equal("hello", result.Text);
            Assert.Equal(expectedWait, job.Clock.Waits[^1]);
        }
    }

    [Theory]
    [MemberData(nameof(PermanentFailures))]
    public async Task APermanentErrorEndsTheJobAtOnce(string provider, string request, string failure)
    {
        var job = new Job(provider);
        job.Answers(request).Enqueue(job.Failure(failure));

        var ex = await Assert.ThrowsAsync<PluginRequestException>(() => job.RunAsync());

        Assert.Equal(int.Parse(failure), ex.HttpStatusCode);
        Assert.Equal(1 + job.CleanupChecks, job.Count(request));
        job.AssertOneJobAndOneCleanupAtTheEnd();
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task AFailedJobIsReportedAtOnce(string provider)
    {
        var job = new Job(provider);
        job.Answers(Status).Enqueue(job.JobFailed);

        var ex = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => job.RunAsync());

        Assert.Contains("bad audio", ex.Message);
        Assert.Equal(1, job.Count(Status));
        job.AssertOneJobAndOneCleanupAtTheEnd();
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task AJobThatNeverFinishesEndsAtItsTimeLimit(string provider)
    {
        var job = new Job(provider) { StatusFallback = static (job, ct) => job.RunningUntilLimit(ct) };

        await Assert.ThrowsAsync<TimeoutException>(() => job.RunAsync());

        Assert.InRange(job.Clock.Elapsed, job.Limit, job.Limit + TimeSpan.FromSeconds(2));
        job.AssertOneJobAndOneCleanupAtTheEnd();
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task SlowChecksCountTowardsTheTimeLimit(string provider)
    {
        var slow = TimeSpan.FromSeconds(20);
        var job = new Job(provider)
        {
            StatusFallback = (job, ct) =>
            {
                var answer = job.RunningUntilLimit(ct);
                if (job.Clock.Elapsed < job.Limit)
                    job.Clock.Advance(slow);
                return answer;
            },
        };

        await Assert.ThrowsAsync<TimeoutException>(() => job.RunAsync());

        Assert.InRange(job.Clock.Elapsed, job.Limit, job.Limit + slow);
        job.AssertOneJobAndOneCleanupAtTheEnd();
    }

    [Theory]
    [InlineData(AssemblyAi, Status)]
    [InlineData(Speechmatics, Status)]
    [InlineData(Speechmatics, Transcript)]
    public async Task RepeatsCountTowardsTheTimeLimit(string provider, string request)
    {
        var job = new Job(provider);
        // One for each minute of the limit, so none is left for the cleanup.
        for (var i = 0; i < job.Limit.TotalMinutes; i++)
            job.Answers(request).Enqueue(job.Failure("429", TimeSpan.FromSeconds(60)));

        await Assert.ThrowsAsync<TimeoutException>(() => job.RunAsync());

        Assert.InRange(job.Clock.Elapsed, job.Limit, job.Limit + TimeSpan.FromSeconds(60));
        job.AssertOneJobAndOneCleanupAtTheEnd();
    }

    [Theory]
    [MemberData(nameof(Requests))]
    public async Task CancellingARetryWaitEndsItAtOnce(string provider, string request)
    {
        var job = new Job(provider);
        job.Answers(request).Enqueue(job.Failure("429", TimeSpan.FromSeconds(50)));
        job.Clock.HoldWaitsOf = TimeSpan.FromSeconds(50);
        using var cts = new CancellationTokenSource();

        var run = job.RunAsync(cts.Token);
        await job.Clock.Held.WaitAsync(s_hangGuard, CancellationToken.None);
        Assert.Equal(0, job.Count("delete"));
        await cts.CancelAsync();

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal(cts.Token, ex.CancellationToken);
        Assert.Equal(1 + job.CleanupChecks, job.Count(request));
        job.AssertOneJobAndOneCleanupAtTheEnd();
    }

    [Theory]
    [MemberData(nameof(Requests))]
    public async Task CancellingARequestEndsItAtOnce(string provider, string request)
    {
        var job = new Job(provider);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        job.Answers(request).Enqueue(async token =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("The delay only ends by cancellation.");
        });
        using var cts = new CancellationTokenSource();

        var run = job.RunAsync(cts.Token);
        await started.Task.WaitAsync(s_hangGuard, CancellationToken.None);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal(1 + job.CleanupChecks, job.Count(request));
        job.AssertOneJobAndOneCleanupAtTheEnd();
    }

    [Fact]
    public async Task AssemblyAiChecksSlowDownAfterTheFirstFew()
    {
        var job = new Job(AssemblyAi) { StatusFallback = static (job, ct) => job.RunningUntilLimit(ct) };

        await Assert.ThrowsAsync<TimeoutException>(() => job.RunAsync());

        Assert.Equal([1, 1, 1, 1, 1, 2, 2, 2], job.Clock.Waits.Take(8));
        Assert.All(job.Clock.Waits.Skip(5), wait => Assert.Equal(2, wait));
    }

    private static TheoryData<string, string, string> WithRequests(params string[] failures)
    {
        var data = new TheoryData<string, string, string>();
        foreach (var (provider, request) in s_requests)
            foreach (var failure in failures)
                data.Add(provider, request, failure);
        return data;
    }

    // Not WaitAsync: its TimeoutException would pass for the provider's own.
    private static async Task AssertCompletesAsync(Task task)
    {
        Assert.True(
            await Task.WhenAny(task, Task.Delay(s_hangGuard, CancellationToken.None)) == task,
            $"Still running after {s_hangGuard.TotalSeconds} seconds.");
        await task;
    }

    /// <summary>One transcription against a scripted provider that finishes the job unless told otherwise.</summary>
    private sealed class Job(string provider) : HttpMessageHandler
    {
        private readonly List<string> _log = [];
        private readonly List<string> _deleted = [];
        private readonly Dictionary<string, Queue<Func<CancellationToken, Task<HttpResponseMessage>>>> _answers = new()
        {
            [Status] = [],
            [Transcript] = [],
        };

        public VirtualClock Clock { get; } = new();

        /// <summary>Answers every status check once the scripted answers are used up; null finishes the job.</summary>
        public Func<Job, CancellationToken, Task<HttpResponseMessage>>? StatusFallback { get; init; }

        public TimeSpan Limit => provider switch
        {
            AssemblyAi => TimeSpan.FromMinutes(5),
            Gladia => TimeSpan.FromMinutes(30),
            Soniox => TimeSpan.FromHours(2),
            _ => TimeSpan.FromMinutes(4),
        };

        /// <summary>AssemblyAI's cleanup checks once more whether a job that was not seen finished has ended.</summary>
        public int CleanupChecks => provider == AssemblyAi ? 1 : 0;

        public Queue<Func<CancellationToken, Task<HttpResponseMessage>>> Answers(string request) => _answers[request];

        public int Count(string request)
        {
            lock (_log)
                return _log.Count(entry => entry == request);
        }

        public Task<HttpResponseMessage> Running(CancellationToken _) => Json(provider switch
        {
            Speechmatics => """{"job":{"status":"running"}}""",
            _ => """{"status":"processing"}""",
        });

        // Ends for the cleanup, whose waits would otherwise move the clock on.
        public Task<HttpResponseMessage> RunningUntilLimit(CancellationToken ct) =>
            Clock.Elapsed < Limit ? Running(ct) : Finished(Status);

        public Task<HttpResponseMessage> JobFailed(CancellationToken _) => Json(provider switch
        {
            AssemblyAi => """{"status":"error","error":"bad audio"}""",
            Speechmatics => """{"job":{"status":"rejected","errors":[{"message":"bad audio"}]}}""",
            _ => """{"status":"error","error_message":"bad audio"}""",
        });

        public Func<CancellationToken, Task<HttpResponseMessage>> Failure(string kind, TimeSpan? retryAfter = null) => kind switch
        {
            "network" => _ => throw new HttpRequestException("Connection reset"),
            // What HttpClient reports for its own timeout.
            "timeout" => _ => throw new TaskCanceledException("Timed out", new TimeoutException()),
            "html" => _ => Json("<html><body>Bad gateway</body></html>"),
            "cut" => _ => Json("""{"status":"proc"""),
            "empty" => _ => Json(""),
            "array" => _ => Json("[]"),
            "charset" => async _ =>
            {
                var response = await Json("<html></html>");
                response.Content.Headers.ContentType!.CharSet = "unknown";
                return response;
            },
            "502 string" => _ => Json("\"bad gateway\"", HttpStatusCode.BadGateway),
            "stall" => async token =>
            {
                Clock.Advance(s_requestTimeout);
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException("The delay only ends by cancellation.");
            },
            _ => async _ =>
            {
                var response = await Json("""{"message":"provider detail"}""", (HttpStatusCode)int.Parse(kind));
                if (retryAfter is { } delay)
                    response.Headers.RetryAfter = new RetryConditionHeaderValue(delay);
                return response;
            },
        };

        public async Task<PluginTranscriptionResult> RunAsync(CancellationToken ct = default)
        {
            var host = new Mock<IPluginHostServices>();
            host.Setup(services => services.LoadSecretAsync("api-key")).ReturnsAsync("test-key");
            using var httpClient = new HttpClient(this, disposeHandler: false);
            ITranscriptionEnginePlugin sut = provider switch
            {
                AssemblyAi => new AssemblyAiPlugin(httpClient) { Clock = Clock },
                Gladia => new GladiaPlugin(httpClient) { Clock = Clock },
                Soniox => new SonioxPlugin(httpClient, timeProvider: Clock),
                _ => new SpeechmaticsPlugin(httpClient) { Clock = Clock },
            };
            using (sut)
            {
                await sut.ActivateAsync(host.Object);
                try
                {
                    var run = sut.TranscribeAsync([1, 2, 3], null, false, null, ct);
                    await AssertCompletesAsync(run);
                    return await run;
                }
                finally
                {
                    await AssertCompletesAsync(sut switch
                    {
                        AssemblyAiPlugin assemblyAi => assemblyAi.FirstCleanupTries,
                        GladiaPlugin gladia => gladia.FirstCleanupTries,
                        SonioxPlugin soniox => soniox.LastCleanupTask,
                        SpeechmaticsPlugin speechmatics => speechmatics.FirstCleanupTries,
                        _ => Task.CompletedTask,
                    });
                }
            }
        }

        public void AssertOneJobAndOneCleanupAtTheEnd()
        {
            Assert.Equal(1, Count("create"));
            Assert.Equal(provider == Speechmatics ? 0 : 1, Count("upload"));
            lock (_log)
            {
                Assert.Contains("delete", _log);
                Assert.DoesNotContain("delete", _log.SkipLast(_deleted.Count));
                Assert.Equal(_deleted.Distinct(), _deleted);
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var kind = request.Method == HttpMethod.Delete ? "delete"
                : request.Method == HttpMethod.Post ? path is "/v2/upload" or "/v1/files" ? "upload" : "create"
                : path.EndsWith("/transcript", StringComparison.Ordinal) ? Transcript
                : Status;
            lock (_log)
            {
                _log.Add(kind);
                if (kind == "delete")
                    _deleted.Add(path);
            }

            return kind switch
            {
                "delete" => Json("{}"),
                "upload" => Json("""
                    {"id":"file-1","upload_url":"https://cdn.example/audio","audio_url":"https://cdn.example/audio"}
                    """),
                "create" => Json("""{"id":"job-1","result_url":"https://api.gladia.io/v2/pre-recorded/job-1"}"""),
                _ when _answers[kind].TryDequeue(out var answer) => answer(cancellationToken),
                Status when StatusFallback is not null => StatusFallback(this, cancellationToken),
                _ => Finished(kind),
            };
        }

        private Task<HttpResponseMessage> Finished(string kind) => Json((provider, kind) switch
        {
            (AssemblyAi, _) => """{"status":"completed","text":"hello"}""",
            (Gladia, _) => """{"status":"done","result":{"transcription":{"full_transcript":"hello"}}}""",
            (Soniox, Status) => """{"status":"completed"}""",
            (Soniox, _) => """{"text":"hello","tokens":[]}""",
            (_, Status) => """{"job":{"status":"done"}}""",
            _ => """{"results":[{"type":"word","alternatives":[{"content":"hello"}]}]}""",
        });

        private static Task<HttpResponseMessage> Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
    }

    /// <summary>
    ///     Waits pass at once and move the time on. The deadlines of cancellation sources only fire when
    ///     the time reaches them.
    /// </summary>
    private sealed class VirtualClock : TimeProvider
    {
        private readonly Lock _gate = new();
        private readonly List<VirtualTimer> _timers = [];
        private readonly List<double> _waits = [];
        private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TimeSpan _elapsed;

        public TimeSpan? HoldWaitsOf { get; set; }
        public Task Held => _held.Task;

        public TimeSpan Elapsed
        {
            get
            {
                lock (_gate)
                    return _elapsed;
            }
        }

        /// <summary>The length of every wait so far, in seconds.</summary>
        public IReadOnlyList<double> Waits
        {
            get
            {
                lock (_gate)
                    return [.. _waits];
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            VirtualTimer timer;
            lock (_gate)
            {
                timer = new VirtualTimer(this, callback, state, _elapsed + dueTime);
                _timers.Add(timer);
                if (state is CancellationTokenSource)
                    return timer;
                _waits.Add(dueTime.TotalSeconds);
            }

            if (dueTime == HoldWaitsOf)
                _held.TrySetResult();
            else
                ThreadPool.QueueUserWorkItem(_ => Advance(dueTime));
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            VirtualTimer[] due;
            lock (_gate)
            {
                _elapsed += by;
                due = [.. _timers.Where(timer => timer.DueAt <= _elapsed).OrderBy(timer => timer.DueAt)];
                _timers.RemoveAll(due.Contains);
            }

            foreach (var timer in due)
                timer.Fire();
        }

        private void Remove(VirtualTimer timer)
        {
            lock (_gate)
                _timers.Remove(timer);
        }

        private sealed class VirtualTimer(VirtualClock owner, TimerCallback callback, object? state, TimeSpan dueAt) : ITimer
        {
            public TimeSpan DueAt => dueAt;

            public void Fire() => callback(state);

            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();

            public void Dispose() => owner.Remove(this);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
